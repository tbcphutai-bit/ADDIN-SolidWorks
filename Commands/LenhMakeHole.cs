#define DEBUG
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;
using System.Drawing;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using ADDIN.Helpers;

namespace ADDIN.Commands
{

    internal class LenhMakeHole
    {
        private class FacePlaneFrame
        {
            public double[] Origin;

            public double[] Normal;

            public double[] AxisU;

            public double[] AxisV;

            public double[] ToModel(double u, double v, double w)
            {
                return new double[3]
                {
                Origin[0] + AxisU[0] * u + AxisV[0] * v + Normal[0] * w,
                Origin[1] + AxisU[1] * u + AxisV[1] * v + Normal[1] * w,
                Origin[2] + AxisU[2] * u + AxisV[2] * v + Normal[2] * w
                };
            }

            public double[] ProjectToPlane(double[] point)
            {
                if (point == null || point.Length < 3)
                {
                    return point;
                }
                double num = point[0] - Origin[0];
                double num2 = point[1] - Origin[1];
                double num3 = point[2] - Origin[2];
                double num4 = num * Normal[0] + num2 * Normal[1] + num3 * Normal[2];
                return new double[3]
                {
                point[0] - Normal[0] * num4,
                point[1] - Normal[1] * num4,
                point[2] - Normal[2] * num4
                };
            }
        }

        internal class RepairHoleLoopCandidate
        {
            public int Index;

            public List<Edge> Edges = new List<Edge>();

            // Sample points of the original inner loop. Used to decide whether
            // the requested Repair profile fully covers the existing hole.
            public List<double[]> SampledPoints = new List<double[]>();

            public double[] FallbackCenter;

            public double Width;
            public double Height;

            public double PerimeterM;
            public double EquivalentDiameterM;

            public double[] MajorDirection;

            // Family metadata in the CURRENT FlatPattern state.  Exact circles
            // are kept as family members when at least one malformed member of
            // the same seed family needs Repair.
            public bool IsExactCircle;
            public double ExactCircleDiameterM;
            public string FamilyKey;
            public string FamilyDisplayName;
            public double FamilyDiameterM;
            public string SourceFeatureName;
            public string SourceFeatureType;

            // V19: source/seed slot metadata.  When the source family is a
            // Hole Wizard slot, these values are authoritative for deciding
            // whether the requested Repair slot is smaller and therefore must
            // use Delete Face + Patch.
            public bool IsSlotFamily;
            public double SeedSlotWidthM;
            public double SeedSlotLengthM;

            // Display only
            public double MeasuredWidthMm => Width * 1000.0;
            public double MeasuredHeightMm => Height * 1000.0;
            public double EquivalentDiameterMm => EquivalentDiameterM * 1000.0;
        }

        public class RepairHoleGroup
        {
            public double EquivalentDiameterMm;

            public double WidthMm;
            public double HeightMm;

            public string DisplayText;

            internal List<RepairHoleLoopCandidate> Candidates =
                new List<RepairHoleLoopCandidate>();

            internal string FamilyKey;
            internal double FamilyDiameterMm;
            internal bool IsSlotFamily;
            internal double SeedSlotWidthMm;
            internal double SeedSlotLengthMm;

            public int Count => Candidates.Count;
            public int MalformedCount => Candidates.Count(candidate => candidate != null && !candidate.IsExactCircle);
            public int ExactCircleCount => Candidates.Count(candidate => candidate != null && candidate.IsExactCircle);

            // NEW
            public double? RecommendedSourceNominalMm;

            public List<double> RecommendedRepairDiametersMm =
                new List<double>();

            public string RecommendedDisplayText;
        }

        public class RepairHoleBatchItem
        {
            public double SourceEquivalentDiameterMm;
            public double SourceWidthMm;
            public double SourceHeightMm;
            public int SourceCount;
            public string SourceDisplayText;

            // Target is decided per row in the Repair table.
            // Plain number, e.g. "4.2" => Circle Ø4.2.
            // AxB, e.g. "5x25" => Loose/Slot 5 x 25.
            public bool RepairAsLoose;
            public double RepairDiameterMm;
            public double RepairSlotWidthMm;
            public double RepairSlotLengthMm;
            public string RepairInputText;

            // True when the requested target does not fully contain the current
            // hole profile and the old hole must be patched before Hole Wizard.
            public bool RequiresRebuildRepair;
        }

        private class FoldedRepairCandidateGeometry
        {
            public RepairHoleLoopCandidate SourceCandidate;
            public RepairHoleLoopCandidate FoldedCandidate;
            public List<Face2> WallFaces = new List<Face2>();
        }

        // LEGACY folded-state mapping helpers retained for compatibility/debugging.
        // V17 FlatPattern Repair does NOT use these helpers: the selected flat face
        // remains active for RH-P, Delete Face + Patch, and Hole Wizard.
        private class FoldedRepairFeatureHint
        {
            public RepairHoleLoopCandidate SourceCandidate;
            public string FeatureName;
            public string FeatureType;

            // V16: identify the pattern family by the seed Hole Wizard size, then
            // preserve the instance identity by the source feature wall-cluster
            // ordinal captured while FlatPattern is still active.  This avoids
            // choosing an arbitrary subset when one CurvePattern owns both exact
            // circles and malformed loops of the same diameter.
            public string SeedFeatureName;
            public double SeedDiameterM;
            public int PatternInstanceCount = -1;
            public int SourceClusterOrdinal = -1;
            public int SourceClusterCount = -1;
        }

        private class FoldedRepairWallCluster
        {
            public string FeatureName;
            public string FeatureType;
            public List<Face2> WallFaces = new List<Face2>();
            public double CylinderDiameterM;

            // Ordinal in the filtered Feature.GetFaces() wall-face sequence.
            // For a circular pattern instance this is stable enough to carry the
            // instance identity from FlatPattern-active to folded state.
            public int PrimaryFaceOrdinal = -1;
        }

        private class FoldedRepairFeatureBucket
        {
            public string FeatureName;
            public string FeatureType;
            public List<FoldedRepairFeatureHint> Hints = new List<FoldedRepairFeatureHint>();
            public List<FoldedRepairWallCluster> Clusters = new List<FoldedRepairWallCluster>();
            public bool UsesSourceInstanceOrdinals;
        }

        private class FoldedRepairPlanarFaceScore
        {
            public Face2 Face;
            public int ClusterCount;
            public double Area;
        }

        private class FoldedRepairClusterPlacement
        {
            public FoldedRepairWallCluster Cluster;
            public List<Edge> BoundaryEdges = new List<Edge>();
            public double[] Center;
            public double U;
            public double V;
        }

        private class RepairFamilyResolutionCacheEntry
        {
            public string SeedName;
            public double FamilyDiameterM;
            public bool IsSlotFamily;
            public double SlotWidthM;
            public double SlotLengthM;
        }

        // V22: one read-only snapshot of the Hole Wizard seed scalar data.
        // The normal path reads GetDefinition() properties directly without
        // AccessSelections, selection changes, PropertyManager, or rebuild.
        private class RepairHoleWizardSeedInfo
        {
            public double DiameterM;
            public bool IsSlot;
            public double SlotWidthM;
            public double SlotLengthM;
            public bool UsedSelectionAccessFallback;
        }

        private class SelectionInfo
        {
            public Face2 Face;

            public Edge Edge;

            public Feature SeedFeature;

            public double[] SidePoint;

            public double[] PickPoint;
        }

        private class EdgeGeometry
        {
            public Curve Curve;

            public double StartParam;

            public double EndParam;

            public double[] Start;

            public double[] End;

            public double[] Mid;

            public double[] Direction;

            public double Length;
        }

        private class OffsetPath
        {
            public readonly List<double[]> Points = new List<double[]>();

            public readonly List<double[]> HolePoints = new List<double[]>();
        }

        private class HolePoint
        {
            public double X;

            public double Y;

            public double Z;
        }

        private class LooseSize
        {
            public double WidthM;

            public double LengthM;
        }

        private readonly ISldWorks swApp;

        // V19 fast scan caches.  Family/seed COM queries are repeated many times
        // for pattern instances; cache them for the duration of one scan.
        private readonly Dictionary<string, RepairFamilyResolutionCacheEntry>
            repairFamilyResolutionCache =
                new Dictionary<string, RepairFamilyResolutionCacheEntry>(StringComparer.OrdinalIgnoreCase);

        // V22: cache Hole Wizard scalar data separately from family resolution.
        // One HoleWzd seed is loaded at most once during a scan.
        private readonly Dictionary<string, RepairHoleWizardSeedInfo>
            repairHoleWizardSeedInfoCache =
                new Dictionary<string, RepairHoleWizardSeedInfo>(StringComparer.OrdinalIgnoreCase);

        // Most recent TaskPane scan is reused for the pre-flight size check so
        // pressing Repair does not immediately scan the same face a second time.
        private Face2 repairLastScannedFace;
        private List<RepairHoleGroup> repairLastScannedGroups;

        // Prevent re-entrant Make Hole selection probes. SolidWorks can fire
        // selection callbacks while another command is restoring/clearing selection.
        // The probe must never walk transient Drawing selections or enter recursively.
        private int makeHoleSelectionProbeBusy;

        // REMOVE:
        // private const double RepairRoundToleranceMm = 0.5;

        // Only use a very small tolerance to group numerical measurement noise.
        private const double RepairGroupingToleranceMm = 0.02;
        private const double RepairCenterDuplicateToleranceM = 0.0001; // 0.1 mm
        private bool holeWizardCommandStarted;
        private double[] pendingHoleWizardSeedPoint;

        private bool pendingHybridPattern;

        private bool pendingSplinePattern;

        private bool curvePatternCommandStarted;

        private int pendingPatternCount;

        private double pendingPatternSpacing;

        private int lastCalculatedPatternCount;

        private double lastCalculatedPatternSpacing;

        private double lastCalculatedPatternUsableLength;

        private double[] lastMakeHoleSidePoint;

        private string trackedPatternSketchName;

        private string trackedLengthVariableName;

        private string trackedPatternFeatureName;

        private string trackedPatternCountDimensionName;

        private string trackedHoleFeatureName;

        private string trackedPatternLengthReference;

        private bool trackedPatternLengthReferenceIsExpression;

        private double trackedPatternLengthMm;

        private double trackedPatternPitchMm;

        private bool trackedLengthUsesVariable;

        private const double PatternUpdateToleranceMm = 0.05;

        private string pendingPatternSketchName;

        private HashSet<string> featureNamesBeforeHoleWizard;

        private bool pendingPatternEquation;

        private string pendingPatternLengthDimensionName;

        private bool pendingPatternLengthIsExpression;

        private double pendingPatternMaxPitchMm;

        private HashSet<string> featureNamesBeforeCurvePattern;

        private System.Windows.Forms.Timer pendingPatternEquationTimer;

        private int pendingPatternEquationPollCount;

        private bool pendingPaintRename;

        private string pendingPaintFeatureName;
        private string pendingHoleLabel;
        private string pendingHoleFamilyId;

        private System.Windows.Forms.Timer pendingPaintRenameTimer;

        private int pendingPaintRenamePollCount;

        public bool HasPendingHybridPattern => pendingHybridPattern;
        internal bool StartedNativeCurvePattern => curvePatternCommandStarted;
        internal bool HasPatternEquationMonitor => pendingPatternEquationTimer != null;
        internal Action<Action> RunDeferredWork { get; set; }

        public LenhMakeHole(ISldWorks app)
        {
            swApp = app;
        }

        private bool IsLineFlowDirection(string direction)
        {
            string a = (direction ?? "").Trim();
            return string.Equals(a, "Line Flow", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "Line Edge", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "Straight Line", StringComparison.OrdinalIgnoreCase);
        }

        private bool IsSplineFlowDirection(string direction)
        {
            return string.Equals((direction ?? "").Trim(), "Spline Flow", StringComparison.OrdinalIgnoreCase);
        }

        // Read-only readiness probe; call after Hole Wizard closes, outside its callbacks.
        public bool CanContinuePendingHoleWizard()
        {
            if (!pendingHybridPattern) return false;
            var active = swApp == null ? null : swApp.ActiveDoc as ModelDoc2;
            ModelDoc2 owner; string component;
            return active != null && TryResolveMakeHoleContext(active, out owner, out component) &&
                FindNewHoleWizardFeature(active) != null;
        }

        public string PendingPatternSummary
        {
            get
            {
                return "Số lỗ: " + pendingPatternCount + "\nBước thực tế: " +
                    (pendingPatternSpacing * 1000).ToString("0.###", CultureInfo.InvariantCulture) + " mm\nBước tối đa P: " +
                    pendingPatternMaxPitchMm.ToString("0.###", CultureInfo.InvariantCulture) + " mm";
            }
        }

        public bool PatternPendingHoleWizard()
        {
            curvePatternCommandStarted = false;
            if (!(swApp?.ActiveDoc is ModelDoc2 modelDoc))
            {
                MessageBox.Show("Hay mo Part truoc.", "Make Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                return false;
            }
            if (!TryResolveMakeHoleContext(modelDoc, out var ownerModel, out var editComponentName))
            {
                MessageBox.Show("PATTERN chi chay trong Part, hoac trong Assembly khi dang Edit Component dung Part da tao Hole Wizard.", "Make Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                return false;
            }
            Debug.WriteLine("[MAKE HOLE] Pattern context. activeType=" + modelDoc.GetType() + ", owner=" + (ownerModel.GetTitle() ?? "") + ", editComponent=" + (editComponentName ?? ""));
            if (!pendingHybridPattern)
            {
                if (pendingPatternEquation)
                {
                    if (TryApplyPendingCurvePatternEquation(modelDoc))
                    {
                        ResetPendingMakeHole();
                        MessageBox.Show("Da gan cong thuc count vao Curve Pattern.", "Make Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                        return true;
                    }
                    MessageBox.Show("Chua tim thay Curve Pattern moi de gan cong thuc. Hay OK Curve Pattern truoc, roi bam Pattern lai.", "Make Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                    return false;
                }
                MessageBox.Show("Khong co Hole Wizard nao dang cho pattern.", "Make Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                return false;
            }
            if (TryRunPendingHybridPattern(modelDoc))
            {
                return true;
            }
            if (curvePatternCommandStarted)
            {
                return true;
            }
            MessageBox.Show("Chua mo duoc Curve Pattern. Trang thai Hole Wizard va duong dan van duoc giu; hay bam Pattern lai hoac bam Cancel de huy.", "Make Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
            return false;
        }

        public void ResetPendingCommand()
        {
            ResetPendingMakeHole();
        }

        public void Run(MakeHoleOptions options)
        {
            holeWizardCommandStarted = false;
            Debug.WriteLine("[MAKE HOLE] build=20260918-selection-probe-safety-v5");
            if (options == null)
            {
                return;
            }
            if (!string.Equals(options.HoleType, "Circle", StringComparison.OrdinalIgnoreCase) && !string.Equals(options.HoleType, "Loose", StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show("Ban dau chi ho tro Circle va Loose. Hole Wizard type se them o buoc tiep theo.", "Make Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                return;
            }
            if (!(swApp?.ActiveDoc is ModelDoc2 modelDoc))
            {
                MessageBox.Show("Hay mo Part truoc.", "Make Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                return;
            }
            if (!TryResolveMakeHoleContext(modelDoc, out var ownerModel, out var editComponentName))
            {
                MessageBox.Show("MAKE HOLE chi chay trong Part, hoac trong Assembly khi dang Edit Component mot Part.", "Make Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                return;
            }
            Debug.WriteLine("[MAKE HOLE] Context. activeType=" + modelDoc.GetType() + ", owner=" + (ownerModel.GetTitle() ?? "") + ", editComponent=" + (editComponentName ?? ""));
            if (pendingHybridPattern)
            {
                MessageBox.Show("Da co lenh Pattern dang cho. Hay tao xong Hole Wizard roi bam nut Pattern.", "Make Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                return;
            }
            if (pendingHoleWizardSeedPoint != null)
            {
                if (!TryPlacePendingHoleWizardPoint(modelDoc))
                {
                    ResetPendingMakeHole();
                    MessageBox.Show("Hay chuyen sang tab Position cua Hole Wizard roi bam Accept lai.", "Make Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                }
                return;
            }
            ClearPendingPaintRename();
            SelectionInfo selection = GetSelection(modelDoc);
            lastMakeHoleSidePoint = IsPoint(selection.SidePoint) ? selection.SidePoint : null;
            if (selection.Edge == null)
            {
                MessageBox.Show("Hay chon 1 edge lam chuan. Co the chon them 1 point de chi phia offset.", "Make Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                return;
            }
            if (selection.Face == null)
            {
                selection.Face = GetFirstAdjacentFace(selection.Edge);
            }
            if (!TryGetEdgeGeometry(selection.Edge, out var geometry))
            {
                MessageBox.Show("Khong doc duoc edge da chon.", "Make Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                return;
            }
            TryDeleteFeatureByName(modelDoc, "MH-DIR");
            try
            {
                bool flag = IsLineFlowDirection(options.Direction);
                bool flag2 = IsSplineFlowDirection(options.Direction);
                bool flag3 = flag || flag2;
                string text = (flag ? "Line Flow" : (flag2 ? "Spline Flow" : "Curve Flow"));
                if (!(flag3 ? CreateStraightEdgeOffsetSketch(modelDoc, selection.Face, selection.Edge, selection.SeedFeature, geometry, selection.SidePoint, options, flag, out var pointCount, out var message) : CreateOffsetOnSurfaceSketch(modelDoc, selection.Face, selection.Edge, selection.SeedFeature, geometry, selection.SidePoint, options, out pointCount, out message)))
                {
                    ResetPendingMakeHole();
                    MessageBox.Show(message, "Make Hole", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
                    return;
                }
                modelDoc.GraphicsRedraw2();
                if (!holeWizardCommandStarted)
                {
                    if (pointCount > 0)
                    {
                        MessageBox.Show("Da tao " + text + " va " + pointCount + " duong chia.", "Make Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                    }
                    else
                    {
                        MessageBox.Show("Da tao duong offset bang SolidWorks, nhung chua doc duoc sketch segment de chia duong. Hay xem log [MAKE HOLE] trong Output.", "Make Hole", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
                    }
                }
            }
            catch (Exception ex)
            {
                ResetPendingMakeHole();
                MessageBox.Show("Loi Make Hole: " + ex.Message, "Make Hole", MessageBoxButtons.OK, MessageBoxIcon.Hand);
            }
        }

        private bool TryResolveMakeHoleContext(ModelDoc2 activeModel, out ModelDoc2 ownerModel, out string editComponentName)
        {
            ownerModel = null;
            editComponentName = null;
            if (activeModel == null)
            {
                return false;
            }
            if (activeModel.GetType() == (int)swDocumentTypes_e.swDocPART)
            {
                ownerModel = activeModel;
                return true;
            }
            if (activeModel.GetType() != (int)swDocumentTypes_e.swDocASSEMBLY || !(activeModel is AssemblyDoc assemblyDoc))
            {
                return false;
            }
            try
            {
                Component2 editComponent = assemblyDoc.GetEditTargetComponent();
                ModelDoc2 editTarget = assemblyDoc.IGetEditTarget2();
                if (editComponent == null || editTarget == null || editTarget.GetType() != (int)swDocumentTypes_e.swDocPART)
                {
                    return false;
                }
                ownerModel = editTarget;
                editComponentName = editComponent.Name2;
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Resolve Edit Component context failed: " + ex.Message);
                return false;
            }
        }

        private ModelDoc2 GetMakeHoleOwnerModel(ModelDoc2 activeModel)
        {
            if (TryResolveMakeHoleContext(activeModel, out var ownerModel, out _))
            {
                return ownerModel;
            }
            return activeModel;
        }

        public void RunRepairHole(MakeHoleOptions options)
        {
            Debug.WriteLine("[REPAIR HOLE] ===== RUN START =====");
            Debug.WriteLine("[REPAIR HOLE] build=20260921-silent-seed-read-v22");
            if (options == null)
            {
                Debug.WriteLine("[REPAIR HOLE] canceled: options=null");
                return;
            }
            if (!(swApp?.ActiveDoc is ModelDoc2 modelDoc))
            {
                MessageBox.Show("Hay mo Part truoc.", "Repair Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                return;
            }
            if (modelDoc.GetType() != 1)
            {
                MessageBox.Show("Repair Hole chi ho tro trong Part.", "Repair Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                return;
            }
            SelectionInfo selection = GetSelection(modelDoc);
            double num = ((options.DiameterMm > 0.0) ? (options.DiameterMm / 1000.0) : 0.0042);
            // Repair Hole uses Hole Wizard "Through Next", so a sheet-metal
            // thickness property is not required. Keep the macro's 2 mm seed only
            // for API initialization when the active Part is a regular solid.
            double num2 = ((options.ThicknessMm > 0.0) ? (options.ThicknessMm / 1000.0) : 0.002);
            bool repairLoose = string.Equals(options.HoleType, "Loose", StringComparison.OrdinalIgnoreCase);
            bool repairFaceScanMode = selection.Face != null
                && selection.Edge == null
                && !IsPoint(selection.SidePoint);

            LooseSize repairLooseSize = null;
            // In face-scan batch mode the target type/size is entered per row in the popup,
            // so do not force the TaskPane HoleType/LooseType onto every group.
            if (!repairFaceScanMode
                && repairLoose
                && !TryParseLooseSize(options.LooseType, out repairLooseSize))
            {
                Debug.WriteLine("[REPAIR HOLE] invalid loose size. value=" + (options.LooseType ?? "<null>"));
                MessageBox.Show("Loose AxB khong hop le. Hay nhap dang 4.2x25 hoac 10x16.", "Repair Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                return;
            }
            if (num2 <= 1E-06)
            {
                MessageBox.Show("Chua co be day vat lieu (板厚) de cut Repair Hole.", "Repair Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                return;
            }
            Debug.WriteLine("[REPAIR HOLE] input. type=" + (repairLoose ? "Loose" : "Circle")
                + ", size=" + (repairLoose ? options.LooseType : options.DiameterMm.ToString("0.###", CultureInfo.InvariantCulture))
                + ", diameterMm=" + (num * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                + ", depthMm=" + (num2 * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                + ", hasFace=" + (selection.Face != null)
                + ", hasEdge=" + (selection.Edge != null)
                + ", hasPoint=" + IsPoint(selection.SidePoint));
            if (selection.Face != null && selection.Edge == null && !IsPoint(selection.SidePoint))
            {
                if (!IsPlanarFace(selection.Face))
                {
                    Debug.WriteLine("[REPAIR HOLE] selected face is not planar.");
                    MessageBox.Show("Mat da chon khong phai mat phang. Hay chon mat flat/unfold.", "Repair Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                    return;
                }
                try
                {
                    if (!TryRepairHolesFromPlanarFace(modelDoc, selection.Face, selection.PickPoint, num, num2, repairLooseSize, options, out var repairedCount, out var message))
                    {
                        Debug.WriteLine("[REPAIR HOLE] face mode failed or cancelled. message=" + message);
                        if (!string.IsNullOrEmpty(message) && !message.Contains("da huy"))
                        {
                            MessageBox.Show(message, "Repair Hole", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
                        }
                        return;
                    }
                    modelDoc.GraphicsRedraw2();
                    Debug.WriteLine("[REPAIR HOLE] face mode completed. type=" + (repairLoose ? "Loose" : "Circle") + ", repaired=" + repairedCount);
                    string repairResult = string.IsNullOrWhiteSpace(message) ? "" : "\r\n" + message;
                    MessageBox.Show("Da tao Repair Hole: " + repairedCount + " lo." + repairResult, "Repair Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                    Debug.WriteLine("[REPAIR HOLE] ===== RUN END ===== success=True");
                    return;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("[REPAIR HOLE] face mode failed: " + ex);
                    MessageBox.Show("Loi Repair Hole: " + ex.Message, "Repair Hole", MessageBoxButtons.OK, MessageBoxIcon.Hand);
                    return;
                }
            }
            if (!TryGetRepairHoleCenter(selection, options, out var center, out var diameterM))
            {
                Debug.WriteLine("[REPAIR HOLE] no usable center. Select planar face for auto-scan, or point/edge for single repair.");
                MessageBox.Show("Hay chon mat phang flat/unfold de tu quet lo, hoac chon point/canh lo can repair.", "Repair Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                return;
            }
            Face2 repairHoleFace = GetRepairHoleFace(selection);
            if (!IsPlanarFace(repairHoleFace))
            {
                MessageBox.Show("Khong tim thay mat phang de sketch repair hole.", "Repair Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                return;
            }
            center = GetClosestPointOnFace(repairHoleFace, center);
            try
            {
                Feature feature;
                if (repairLoose)
                {
                    FacePlaneFrame frame = CreateFacePlaneFrame(repairHoleFace);
                    double[] direction = GetRepairLooseDirection(selection, frame);
                    List<double[]> centers = new List<double[]> { center };
                    List<double[]> directions = new List<double[]> { direction };
                    int slotCount;
                    string wizardMessage;
                    feature = TryCreateRepairHoleWizardCuts(
                        modelDoc,
                        repairHoleFace,
                        selection.PickPoint,
                        centers,
                        directions,
                        null,
                        repairLooseSize,
                        diameterM,
                        num2,
                        out slotCount,
                        out wizardMessage);
                    Debug.WriteLine("[REPAIR HOLE] single loose Hole Wizard result. slots=" + slotCount
                        + ", message=" + wizardMessage
                        + ", feature=" + ((feature == null) ? "null" : SafeFeatureName(feature)));
                }
                else
                {
                    string wizardMessage;
                    int wizardCount;
                    feature = TryCreateRepairHoleWizardCuts(
                        modelDoc,
                        repairHoleFace,
                        selection.PickPoint,
                        new List<double[]> { center },
                        null,
                        null,
                        null,
                        diameterM,
                        num2,
                        out wizardCount,
                        out wizardMessage);
                    if (feature == null)
                    {
                        Debug.WriteLine("[REPAIR HOLE] single Hole Wizard failed. reason=" + wizardMessage);
                    }
                }
                modelDoc.GraphicsRedraw2();
                if (feature == null)
                {
                    MessageBox.Show("Chua tao duoc cut Repair Hole. Hay chon mat/canh ro hon roi thu lai.", "Repair Hole", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
                }
                else
                {
                    ApplyRepairHoleFeatureName(modelDoc, feature, options);
                    MessageBox.Show("Da tao Repair Hole.", "Repair Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                }
                Debug.WriteLine("[REPAIR HOLE] ===== RUN END ===== success=" + (feature != null));
            }
            catch (Exception ex2)
            {
                Debug.WriteLine("[REPAIR HOLE] single mode failed: " + ex2);
                MessageBox.Show("Loi Repair Hole: " + ex2.Message, "Repair Hole", MessageBoxButtons.OK, MessageBoxIcon.Hand);
            }
        }


        /// <summary>
        /// Clears the temporary Repair Hole scan and feature lookup data.
        /// </summary>
        public void ClearRepairHoleCache()
        {
            repairLastScannedFace = null;
            repairLastScannedGroups = null;
            repairFamilyResolutionCache.Clear();
            repairHoleWizardSeedInfoCache.Clear();
        }

        /// <summary>
        /// TaskPane bridge: scans exactly one currently selected planar face.
        /// This method is read-only; it does not create or delete model features.
        /// </summary>
        public bool ScanSelectedFaceForRepair(
            out Face2 face,
            out List<RepairHoleGroup> groups,
            out string message)
        {
            face = null;
            groups = new List<RepairHoleGroup>();
            message = "";

            if (!(swApp?.ActiveDoc is ModelDoc2 model))
            {
                message = "Hãy mở Part trước.";
                return false;
            }

            if (model.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                message = "Repair Hole chỉ hỗ trợ trong Part.";
                return false;
            }

            SelectionMgr selectionMgr = model.SelectionManager as SelectionMgr;
            int selectedCount = selectionMgr?.GetSelectedObjectCount2(-1) ?? 0;

            if (selectionMgr == null || selectedCount != 1)
            {
                message = "Hãy chọn đúng 1 mặt phẳng rồi bấm Xác nhận.";
                return false;
            }

            int selectedType = -1;
            object selectedObject = null;
            try
            {
                selectedType = selectionMgr.GetSelectedObjectType3(1, -1);
                selectedObject = selectionMgr.GetSelectedObject6(1, -1);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE TASKPANE] read selection failed: " + ex.Message);
            }

            if (selectedType != (int)swSelectType_e.swSelFACES
                || !(selectedObject is Face2 selectedFace))
            {
                message = "Đối tượng đã chọn không phải mặt. Hãy chọn 1 mặt phẳng rồi bấm Xác nhận.";
                return false;
            }

            if (!IsPlanarFace(selectedFace))
            {
                message = "Mặt đã chọn không phải mặt phẳng. Hãy chọn mặt flat/unfold.";
                return false;
            }

            List<RepairHoleLoopCandidate> candidates =
                ScanRepairHoleLoops(selectedFace, out string scanMessage);

            if (candidates == null || candidates.Count == 0)
            {
                message = !string.IsNullOrWhiteSpace(scanMessage)
                    ? scanMessage
                    : "Không tìm thấy lỗ cần Repair.";
                return false;
            }

            List<RepairHoleGroup> scannedGroups =
                GroupRepairHoleCandidates(candidates);

            if (scannedGroups == null || scannedGroups.Count == 0)
            {
                message = "Không phân nhóm được lỗ cần Repair.";
                return false;
            }

            face = selectedFace;
            groups = scannedGroups;
            repairLastScannedFace = selectedFace;
            repairLastScannedGroups = scannedGroups;

            Debug.WriteLine(
                "[REPAIR HOLE TASKPANE] scan success. groups="
                + groups.Count.ToString(CultureInfo.InvariantCulture)
                + ", candidates="
                + candidates.Count.ToString(CultureInfo.InvariantCulture));

            return true;
        }

        /// <summary>
        /// TaskPane bridge: determines which selected Repair rows require
        /// Delete Face + Patch before the replacement Hole Wizard.
        /// </summary>
        public bool CheckRebuildRepairRequired(
            Face2 sourceFace,
            List<RepairHoleGroup> groups,
            List<RepairHoleBatchItem> items,
            out List<RepairHoleBatchItem> rebuildItems)
        {
            rebuildItems = new List<RepairHoleBatchItem>();

            if (sourceFace == null
                || groups == null
                || items == null
                || items.Count == 0)
            {
                return false;
            }

            rebuildItems =
                MarkRepairItemsRequiringRebuild(
                    sourceFace,
                    groups,
                    items);

            return rebuildItems.Count > 0;
        }

        /// <summary>
        /// TaskPane bridge for the confirmation message shown before
        /// topology-changing Repair.
        /// </summary>
        public string GetRebuildRepairWarningMessage(
            List<RepairHoleBatchItem> rebuildItems)
        {
            return BuildRebuildRepairWarning(rebuildItems);
        }

        /// <summary>
        /// TaskPane bridge: executes the rows already entered in the TaskPane.
        /// No modal Repair input dialog is opened here.
        /// </summary>
        public bool ExecuteRepairHoleBatch(
            Face2 sourceFace,
            List<RepairHoleBatchItem> repairItems,
            MakeHoleOptions options,
            out int repairedCount,
            out string message)
        {
            repairedCount = 0;
            message = "";

            if (!(swApp?.ActiveDoc is ModelDoc2 model))
            {
                message = "Hãy mở Part trước.";
                return false;
            }

            if (model.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                message = "Repair Hole chỉ hỗ trợ trong Part.";
                return false;
            }

            if (sourceFace == null || !IsPlanarFace(sourceFace))
            {
                message = "Mặt Repair đã lưu không còn hợp lệ. Hãy chọn mặt và Xác nhận lại.";
                return false;
            }

            if (repairItems == null || repairItems.Count == 0)
            {
                message = "Không có nhóm lỗ nào được nhập kích thước Repair.";
                return false;
            }

            if (options == null)
            {
                options = new MakeHoleOptions();
            }

            // Through Next does not need the true material thickness. Keep the same
            // API seed used by the legacy Repair workflow.
            double depthM =
                options.ThicknessMm > 0.0
                    ? options.ThicknessMm / 1000.0
                    : 0.002;

            // V19: reuse the exact TaskPane scan when the same Face2 is still
            // alive.  Xác nhận already performed the expensive family scan; doing
            // it again here only burns COM time before any topology has changed.
            List<RepairHoleGroup> groups = null;
            string scanMessage = "";
            if (repairLastScannedGroups != null
                && repairLastScannedGroups.Count > 0
                && repairLastScannedFace != null
                && AreSameEntities(repairLastScannedFace, sourceFace))
            {
                groups = repairLastScannedGroups;
                Debug.WriteLine("[REPAIR HOLE FAST] reuse TaskPane scan for preflight.");
            }
            else
            {
                List<RepairHoleLoopCandidate> candidates =
                    ScanRepairHoleLoops(sourceFace, out scanMessage);
                groups = GroupRepairHoleCandidates(candidates);
            }

            if (groups == null || groups.Count == 0)
            {
                message = !string.IsNullOrWhiteSpace(scanMessage)
                    ? scanMessage
                    : "Không tìm lại được nhóm lỗ để Repair.";
                return false;
            }

            MarkRepairItemsRequiringRebuild(
                sourceFace,
                groups,
                repairItems);

            double[] wizardPickPoint = null;
            try
            {
                SelectionInfo selection = GetSelection(model);
                if (selection != null && IsPoint(selection.PickPoint))
                {
                    wizardPickPoint = selection.PickPoint;
                }
            }
            catch
            {
            }

            return ExecuteRepairHoleBatchCore(
                model,
                sourceFace,
                wizardPickPoint,
                depthM,
                options,
                repairItems,
                out repairedCount,
                out message);
        }

        private SelectionInfo GetSelection(ModelDoc2 model)
        {
            SelectionInfo selectionInfo = new SelectionInfo();
            SelectionMgr selectionMgr = model.SelectionManager as SelectionMgr;
            int num = selectionMgr?.GetSelectedObjectCount2(-1) ?? 0;
            for (int i = 1; i <= num; i++)
            {
                object selectedObject = selectionMgr.GetSelectedObject6(i, -1);
                int selectedObjectType = selectionMgr.GetSelectedObjectType3(i, -1);
                double[] selectedPoint = TryGetSelectionPoint(selectionMgr, i, selectedObject, selectedObjectType);
                Debug.WriteLine("[MAKE HOLE] Selection #" + i + " type=" + selectedObjectType + ", object=" + ((selectedObject == null) ? "null" : selectedObject.GetType().FullName) + ", point=" + (IsPoint(selectedPoint) ? ((selectedPoint[0] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "," + (selectedPoint[1] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "," + (selectedPoint[2] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)) : "null"));
                if (selectionInfo.PickPoint == null && IsPoint(selectedPoint))
                {
                    selectionInfo.PickPoint = selectedPoint;
                }
                if (selectionInfo.Face == null && selectedObjectType == 2)
                {
                    selectionInfo.Face = selectedObject as Face2;
                }
                else if (selectedObjectType == 1)
                {
                    if (selectionInfo.Edge == null)
                    {
                        selectionInfo.Edge = selectedObject as Edge;
                    }
                }
                else if (selectionInfo.SidePoint == null && IsPoint(selectedPoint))
                {
                    selectionInfo.SidePoint = selectedPoint;
                }
                else if (selectionInfo.SeedFeature == null && selectedObjectType == 22)
                {
                    selectionInfo.SeedFeature = TryGetSelectedFeature(model, selectionMgr, selectedObject, i);
                }
                else if (selectionInfo.SeedFeature == null && selectedObject is Feature)
                {
                    selectionInfo.SeedFeature = selectedObject as Feature;
                }
                else if (selectionInfo.SeedFeature == null)
                {
                    selectionInfo.SeedFeature = TryGetFeatureFromSelection(selectedObject);
                }
            }
            return selectionInfo;
        }

        private Feature TryGetSelectedFeature(ModelDoc2 model, SelectionMgr selMgr, object selected, int index)
        {
            if (selected is Feature feature)
            {
                Debug.WriteLine("[MAKE HOLE] Selection BODYFEATURES direct feature: " + SafeFeatureName(feature));
                return feature;
            }
            Feature feature2 = TryGetFeatureFromSelection(selected);
            if (feature2 != null)
            {
                return feature2;
            }
            return null;
        }

        private string TryCreatePatternLengthReference(ModelDoc2 model, List<SketchSegment> patternSegments)
        {
            pendingPatternLengthIsExpression = false;
            string text = TryCreateCurveLengthDimension(model, patternSegments);
            if (!string.IsNullOrWhiteSpace(text))
            {
                trackedLengthUsesVariable = false;
                Debug.WriteLine("[MAKE HOLE] Pattern length reference uses SolidWorks dimension directly: " + text);
                return text;
            }
            string text2 = TryCreateMeasuredLengthExpression();
            if (!string.IsNullOrWhiteSpace(text2))
            {
                Debug.WriteLine("[MAKE HOLE] Pattern length reference uses measured numeric length: " + text2 + "mm");
                return text2;
            }
            string text3 = TryCreateUsableLengthEquationVariable(model);
            Debug.WriteLine("[MAKE HOLE] Pattern length reference fallback variable: " + (text3 ?? "null"));
            return text3;
        }

        private string TryCreateMeasuredLengthExpression()
        {
            double num = 0.0;
            if (lastCalculatedPatternUsableLength > 1E-06)
            {
                num = lastCalculatedPatternUsableLength * 1000.0;
            }
            else if (pendingPatternSpacing > 1E-06 && pendingPatternCount > 1)
            {
                num = pendingPatternSpacing * 1000.0 * (double)(pendingPatternCount - 1);
            }
            if (num <= 0.001)
            {
                return null;
            }
            pendingPatternLengthIsExpression = true;
            trackedLengthUsesVariable = false;
            trackedLengthVariableName = null;
            trackedPatternSketchName = pendingPatternSketchName;
            trackedPatternLengthMm = num;
            trackedPatternPitchMm = pendingPatternMaxPitchMm;
            string text = num.ToString("0.###", CultureInfo.InvariantCulture);
            Debug.WriteLine("[MAKE HOLE] Pattern length reference uses direct measured expression: " + text + "mm, sketch=" + trackedPatternSketchName);
            return text;
        }

        private string TryCreateUsableLengthEquationVariable(ModelDoc2 model)
        {
            if (model == null)
            {
                return null;
            }
            double num = 0.0;
            if (lastCalculatedPatternUsableLength > 1E-06)
            {
                num = lastCalculatedPatternUsableLength * 1000.0;
            }
            else if (pendingPatternSpacing > 1E-06 && pendingPatternCount > 1)
            {
                num = pendingPatternSpacing * 1000.0 * (double)(pendingPatternCount - 1);
            }
            if (num <= 0.001)
            {
                Debug.WriteLine("[MAKE HOLE] Usable length variable skip. invalid length.");
                return null;
            }
            string text = "TAI_MAKE_HOLE_LEN_" + DateTime.Now.ToString("HHmmssfff", CultureInfo.InvariantCulture);
            string equation = "\"" + text + "\" = " + num.ToString("0.###", CultureInfo.InvariantCulture);
            bool flag = AddOrUpdateEquation(model, equation);
            Debug.WriteLine("[MAKE HOLE] Usable length variable. ok=" + flag + ", name=" + text + ", value=" + num.ToString("0.###", CultureInfo.InvariantCulture) + "mm");
            if (flag)
            {
                TrackMakeHoleLengthVariable(text, num);
            }
            return flag ? text : null;
        }

        private bool IsBadCurveLengthDimension(string dimensionName, double dimensionMm, double expectedMm)
        {
            string text = dimensionName ?? "";
            if (dimensionMm <= 0.001)
            {
                return true;
            }
            if (text.StartsWith("RD", StringComparison.OrdinalIgnoreCase)
                || text.IndexOf("@Annotations", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
            if (expectedMm > 0.001)
            {
                double num = Math.Max(1.0, expectedMm * 0.05);
                double num2 = Math.Abs(dimensionMm - expectedMm);
                bool flag = num2 <= num;
                Debug.WriteLine("[MAKE HOLE] Length dimension check. name=" + text + ", dim=" + dimensionMm.ToString("0.###", CultureInfo.InvariantCulture) + "mm, expected=" + expectedMm.ToString("0.###", CultureInfo.InvariantCulture) + "mm, diff=" + num2.ToString("0.###", CultureInfo.InvariantCulture) + "mm, tol=" + num.ToString("0.###", CultureInfo.InvariantCulture) + "mm, accepted=" + flag);
                return !flag;
            }
            if (text.StartsWith("R", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }

        private void TryDeleteDisplayDimension(ModelDoc2 model, DisplayDimension displayDimension)
        {
            if (model == null || displayDimension == null)
            {
                return;
            }
            try
            {
                if (displayDimension.GetAnnotation() is Annotation annotation && annotation.Select3(Append: false, null))
                {
                    model.EditDelete();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Delete bad length dimension failed: " + ex.Message);
            }
            try
            {
                model.ClearSelection2(All: true);
            }
            catch
            {
            }
        }

        private void TrackMakeHoleLengthVariable(string variableName, double lengthMm)
        {
            trackedPatternSketchName = pendingPatternSketchName;
            trackedLengthVariableName = variableName;
            trackedPatternLengthMm = lengthMm;
            trackedPatternPitchMm = pendingPatternMaxPitchMm;
            trackedLengthUsesVariable = !string.IsNullOrWhiteSpace(variableName);
            Debug.WriteLine("[MAKE HOLE] Track length variable. sketch=" + trackedPatternSketchName + ", variable=" + trackedLengthVariableName + ", lengthMm=" + trackedPatternLengthMm.ToString("0.###", CultureInfo.InvariantCulture));
        }

        private void ClearTrackedMakeHoleUpdate()
        {
            trackedPatternSketchName = null;
            trackedLengthVariableName = null;
            trackedPatternFeatureName = null;
            trackedPatternCountDimensionName = null;
            trackedHoleFeatureName = null;
            trackedPatternLengthReference = null;
            trackedPatternLengthReferenceIsExpression = false;
            trackedPatternLengthMm = 0.0;
            trackedPatternPitchMm = 0.0;
            trackedLengthUsesVariable = false;
        }

        public bool IsMakeHoleUpdateRequired()
        {
            return IsMakeHoleUpdateRequired(trackedPatternPitchMm);
        }

        public bool IsMakeHoleUpdateRequired(double currentPitchMm)
        {
            // This method is typically called by UI/selection-change code.
            // Never allow it to re-enter: SolidWorks may fire another selection
            // notification while a command is restoring a sketch/view.
            if (Interlocked.Exchange(ref makeHoleSelectionProbeBusy, 1) != 0)
            {
                Debug.WriteLine("[MAKE HOLE SAFE] Update-required probe skipped: re-entry.");
                return false;
            }

            try
            {
                if (!(swApp?.ActiveDoc is ModelDoc2 activeModel))
                {
                    return false;
                }

                // Make Hole update is valid only for a Part, or an Assembly while
                // editing a Part component. A Drawing selection (for example a
                // section-view sketch created by DIM MAT CAT) must be ignored.
                if (!TryResolveMakeHoleContext(activeModel, out _, out _))
                {
                    Debug.WriteLine("[MAKE HOLE SAFE] Update-required probe skipped: active document is not a Make Hole context.");
                    return false;
                }

                if (!TryGetSelectedCurvePattern(activeModel, out var ownerModel, out var patternFeature, out _))
                {
                    return false;
                }

                try
                {
                    if (patternFeature.IsSuppressed())
                    {
                        return false;
                    }
                }
                catch
                {
                }

                if (currentPitchMm <= 0.001 && trackedPatternPitchMm <= 0.001)
                {
                    return false;
                }

                // Enable Update hole for any active Curve Pattern selected on the
                // FeatureManager tree (both equal-spaced Make Hole patterns and
                // non-equal-spaced / LibraryFeature patterns), matching
                // MakeHolePropertyManagerPage.ValidateUpdate.
                return true;
            }
            catch (Exception ex)
            {
                // Do not let an exception escape a SolidWorks selection callback.
                Debug.WriteLine("[MAKE HOLE SAFE] Update-required probe failed: " + ex);
                return false;
            }
            finally
            {
                Volatile.Write(ref makeHoleSelectionProbeBusy, 0);
            }
        }

        public bool CleanupTrackedMakeHoleEquationsIfFeatureMissing()
        {
            if (!(swApp?.ActiveDoc is ModelDoc2 activeModel))
            {
                return false;
            }

            // Never scan/delete Make Hole equations while a Drawing is active.
            // Selection/view changes from DIM MAT CAT can trigger UI refresh code.
            if (!TryResolveMakeHoleContext(activeModel, out var modelDoc, out _))
            {
                Debug.WriteLine("[MAKE HOLE SAFE] Cleanup skipped: active document is not a Make Hole context.");
                return false;
            }

            if (string.IsNullOrWhiteSpace(trackedPatternSketchName) && string.IsNullOrWhiteSpace(trackedLengthVariableName) && string.IsNullOrWhiteSpace(trackedPatternFeatureName) && string.IsNullOrWhiteSpace(trackedPatternCountDimensionName) && string.IsNullOrWhiteSpace(trackedHoleFeatureName))
            {
                return false;
            }
            bool flag = !string.IsNullOrWhiteSpace(trackedPatternSketchName) && FindSketchByName(modelDoc, trackedPatternSketchName) == null;
            bool flag2 = !string.IsNullOrWhiteSpace(trackedPatternFeatureName) && FindFeatureByName(modelDoc, trackedPatternFeatureName) == null;
            bool flag3 = !string.IsNullOrWhiteSpace(trackedHoleFeatureName) && FindFeatureByName(modelDoc, trackedHoleFeatureName) == null;
            if (!flag && !flag2 && !flag3)
            {
                return false;
            }
            bool flag4 = false;
            if (!string.IsNullOrWhiteSpace(trackedLengthVariableName))
            {
                flag4 |= DeleteEquationByLeftSide(modelDoc, "\"" + trackedLengthVariableName + "\"");
            }
            if (!string.IsNullOrWhiteSpace(trackedPatternCountDimensionName))
            {
                flag4 |= DeleteEquationByLeftSide(modelDoc, "\"" + trackedPatternCountDimensionName + "\"");
            }
            if (!string.IsNullOrWhiteSpace(trackedPatternCountDimensionName))
            {
                flag4 |= DeleteEquationsContaining(modelDoc, trackedPatternCountDimensionName);
            }
            if (!string.IsNullOrWhiteSpace(trackedPatternFeatureName))
            {
                flag4 |= DeleteEquationsContaining(modelDoc, trackedPatternFeatureName);
            }
            if (!string.IsNullOrWhiteSpace(trackedHoleFeatureName))
            {
                flag4 |= DeleteEquationsContaining(modelDoc, trackedHoleFeatureName);
            }
            if (!flag4 && !string.IsNullOrWhiteSpace(trackedPatternFeatureName))
            {
                flag4 |= DeleteEquationByLeftSide(modelDoc, "\"D1@" + trackedPatternFeatureName + "\"");
            }
            Debug.WriteLine("[MAKE HOLE] Cleanup tracked equations. missingSketch=" + flag + ", missingPattern=" + flag2 + ", missingHole=" + flag3 + ", holeFeature=" + trackedHoleFeatureName + ", patternFeature=" + trackedPatternFeatureName + ", countDim=" + trackedPatternCountDimensionName + ", lengthVar=" + trackedLengthVariableName + ", deleted=" + flag4);
            ClearTrackedMakeHoleUpdate();
            try
            {
                modelDoc.EditRebuild3();
            }
            catch
            {
            }
            return flag4;
        }

        private double GetCurrentTrackedPatternLengthMm(ModelDoc2 model)
        {
            if (model == null || string.IsNullOrWhiteSpace(trackedPatternSketchName))
            {
                return 0.0;
            }
            Sketch sketch = FindSketchByName(model, trackedPatternSketchName);
            if (sketch == null)
            {
                Debug.WriteLine("[MAKE HOLE] Current length check failed. sketch not found: " + trackedPatternSketchName);
                return 0.0;
            }
            List<SketchSegment> usableSketchSegments = GetUsableSketchSegments(sketch);
            SketchSegment sketchSegment = FindLongestSketchSegment(usableSketchSegments);
            if (sketchSegment == null)
            {
                return 0.0;
            }
            double result = GetSketchSegmentApproxLength(sketchSegment) * 1000.0;
            Debug.WriteLine("[MAKE HOLE] Current tracked pattern length=" + result.ToString("0.###", CultureInfo.InvariantCulture) + "mm, sketch=" + trackedPatternSketchName);
            return result;
        }

        public bool UpdateTrackedMakeHolePattern()
        {
            return UpdateTrackedMakeHolePattern(trackedPatternPitchMm);
        }

        public bool UpdateTrackedMakeHolePattern(double newPitchMm)
        {
            if (!(swApp?.ActiveDoc is ModelDoc2 activeModel))
            {
                MessageBox.Show("Hay mo Part truoc.", "Update Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                return false;
            }
            if (!TryGetSelectedCurvePattern(activeModel, out var ownerModel, out var patternFeature, out var selectionError))
            {
                MessageBox.Show(selectionError, "Update Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                return false;
            }

            double pitchMm = Math.Max(0.001, newPitchMm);
            bool isEqualSpaced = IsCurvePatternEqualSpaced(patternFeature);
            Dimension targetDimObj;
            string patternDimensionName = ResolveCurvePatternTargetDimension(ownerModel, patternFeature, isEqualSpaced, out targetDimObj);
            if (string.IsNullOrWhiteSpace(patternDimensionName))
            {
                patternDimensionName = "D1@" + SafeFeatureName(patternFeature);
                Debug.WriteLine("[MAKE HOLE] Update pattern dimension fallback=" + patternDimensionName);
            }
            else
            {
                Debug.WriteLine("[MAKE HOLE] Update pattern dimension=" + patternDimensionName + ", equalSpaced=" + isEqualSpaced);
            }

            string currentEquation = FindEquationByLeftSide(ownerModel, patternDimensionName);
            string fallbackPatternDimensionName = "D1@" + SafeFeatureName(patternFeature);
            if (string.IsNullOrWhiteSpace(currentEquation) && !string.Equals(patternDimensionName, fallbackPatternDimensionName, StringComparison.OrdinalIgnoreCase))
            {
                string fallbackEq = FindEquationByLeftSide(ownerModel, fallbackPatternDimensionName);
                if (!string.IsNullOrWhiteSpace(fallbackEq))
                {
                    currentEquation = fallbackEq;
                    patternDimensionName = fallbackPatternDimensionName;
                    Debug.WriteLine("[MAKE HOLE] Update found equation by fallback dimension=" + patternDimensionName);
                }
            }

            double currentLengthMm = 0.0;
            string patternSketchName = null;
            bool parsedExistingEquation = TryParsePatternLengthReference(currentEquation, out var lengthReference, out var lengthReferenceIsExpression);
            Debug.WriteLine("[MAKE HOLE] Update existing equation. equalSpaced=" + isEqualSpaced + ", found=" + (!string.IsNullOrWhiteSpace(currentEquation)) + ", parsed=" + parsedExistingEquation + ", equation=" + (currentEquation ?? ""));

            // Non-equal-spaced Curve Pattern (e.g. LibraryFeature with Spacing equation or direct D1Spacing):
            // Never write an instance-count formula into a linear spacing dimension!
            if (!isEqualSpaced)
            {
                return UpdateUnequalSpacedCurvePattern(ownerModel, patternFeature, patternDimensionName, targetDimObj, currentEquation, parsedExistingEquation, lengthReference, lengthReferenceIsExpression, pitchMm);
            }

            if (!parsedExistingEquation)
            {
                currentLengthMm = GetSelectedPatternPathLengthMm(ownerModel, patternFeature, out patternSketchName);
                Debug.WriteLine("[MAKE HOLE] Update create equation from selected path. length=" + currentLengthMm.ToString("0.###", CultureInfo.InvariantCulture) + "mm, sketch=" + (patternSketchName ?? ""));
                if (currentLengthMm <= 0.001)
                {
                    MessageBox.Show("Khong doc duoc chieu dai duong dan cua Curve Pattern da chon de tao lai cong thuc.", "Update Hole", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
                    return false;
                }
                lengthReference = currentLengthMm.ToString("0.###", CultureInfo.InvariantCulture);
                lengthReferenceIsExpression = true;
            }
            else if (lengthReferenceIsExpression)
            {
                if (!double.TryParse(lengthReference, NumberStyles.Float, CultureInfo.InvariantCulture, out var storedLengthMm) || storedLengthMm <= 0.001)
                {
                    MessageBox.Show("Khong doc duoc gia tri chieu dai co dinh cua Curve Pattern da chon.", "Update Hole", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
                    return false;
                }
                currentLengthMm = GetSelectedPatternPathLengthMm(ownerModel, patternFeature, out patternSketchName);
                if (currentLengthMm > 0.001)
                {
                    lengthReference = currentLengthMm.ToString("0.###", CultureInfo.InvariantCulture);
                    Debug.WriteLine("[MAKE HOLE] Update fixed pattern length from parent sketch. old=" + storedLengthMm.ToString("0.###", CultureInfo.InvariantCulture) + "mm, new=" + lengthReference + "mm, sketch=" + (patternSketchName ?? ""));
                }
                else
                {
                    currentLengthMm = storedLengthMm;
                    Debug.WriteLine("[MAKE HOLE] Parent sketch length unavailable. Keep stored fixed length=" + currentLengthMm.ToString("0.###", CultureInfo.InvariantCulture) + "mm.");
                }
            }
            else
            {
                currentLengthMm = GetSelectedPatternPathLengthMm(ownerModel, patternFeature, out patternSketchName);
            }
            bool patternEquationUpdated = TryUpdateSelectedPatternCountEquation(ownerModel, patternFeature, patternDimensionName, pitchMm, lengthReference, lengthReferenceIsExpression);
            if (patternEquationUpdated)
            {
                trackedPatternSketchName = patternSketchName;
                trackedPatternFeatureName = SafeFeatureName(patternFeature);
                trackedPatternCountDimensionName = patternDimensionName;
                trackedPatternLengthMm = currentLengthMm;
                trackedPatternPitchMm = pitchMm;
                trackedPatternLengthReference = lengthReference;
                trackedPatternLengthReferenceIsExpression = lengthReferenceIsExpression;
                RebuildEquationsAndModel(ownerModel);
                Debug.WriteLine("[MAKE HOLE] Update selected Make Hole ok. pattern=" + trackedPatternFeatureName + ", lengthReference=" + lengthReference + ", numericLength=" + lengthReferenceIsExpression + ", currentLength=" + currentLengthMm.ToString("0.###", CultureInfo.InvariantCulture) + "mm, newPitch=" + trackedPatternPitchMm.ToString("0.###", CultureInfo.InvariantCulture) + "mm");
                string lengthMessage = lengthReferenceIsExpression
                    ? (", Length=" + currentLengthMm.ToString("0.###", CultureInfo.InvariantCulture) + " mm")
                    : ", giu nguyen tham chieu chieu dai";
                MessageBox.Show("Da update " + trackedPatternFeatureName + ".\r\nPitch=" + pitchMm.ToString("0.###", CultureInfo.InvariantCulture) + " mm" + lengthMessage + ".", "Update Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                return true;
            }
            MessageBox.Show("Update Make Hole Pattern that bai.", "Update Hole", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
            return false;
        }

        private bool UpdateUnequalSpacedCurvePattern(ModelDoc2 ownerModel, Feature patternFeature, string spacingDimensionName,
            Dimension spacingDimObj, string currentEquation, bool parsedExistingEquation, string lengthReference,
            bool lengthReferenceIsExpression, double pitchMm)
        {
            string patternSketchName;
            double currentLengthMm = GetSelectedPatternPathLengthMm(ownerModel, patternFeature, out patternSketchName);
            bool updated = false;
            string detailMessage;

            if (parsedExistingEquation)
            {
                if (lengthReferenceIsExpression && currentLengthMm > 0.001)
                {
                    lengthReference = currentLengthMm.ToString("0.###", CultureInfo.InvariantCulture);
                }
                string spacingEquation = BuildPatternSpacingEquation(spacingDimensionName, lengthReference, pitchMm, lengthReferenceIsExpression);
                updated = AddOrUpdateEquation(ownerModel, spacingEquation);
                Debug.WriteLine("[MAKE HOLE] Update spacing equation. pattern=" + SafeFeatureName(patternFeature) + ", ok=" + updated + ", equation=" + spacingEquation);
                detailMessage = lengthReferenceIsExpression
                    ? (", Length=" + currentLengthMm.ToString("0.###", CultureInfo.InvariantCulture) + " mm")
                    : ", giu nguyen tham chieu chieu dai";
            }
            else if (!string.IsNullOrWhiteSpace(currentEquation))
            {
                string directEquation = "\"" + spacingDimensionName + "\" = " +
                    Math.Round(pitchMm, 3, MidpointRounding.AwayFromZero).ToString("0.###", CultureInfo.InvariantCulture);
                updated = AddOrUpdateEquation(ownerModel, directEquation);
                Debug.WriteLine("[MAKE HOLE] Update direct spacing equation. pattern=" + SafeFeatureName(patternFeature) + ", ok=" + updated + ", equation=" + directEquation);
                detailMessage = ", cap nhat truc tiep buoc lo (Spacing)";
            }
            else
            {
                if (spacingDimObj != null)
                {
                    try
                    {
                        spacingDimObj.SystemValue = pitchMm / 1000.0;
                        updated = true;
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine("[MAKE HOLE] Set spacing SystemValue failed: " + ex.Message);
                    }
                }
                if (!updated)
                {
                    try
                    {
                        var data = patternFeature.GetDefinition() as CurveDrivenPatternFeatureData;
                        if (data != null && data.AccessSelections(ownerModel, null))
                        {
                            try
                            {
                                data.D1Spacing = pitchMm / 1000.0;
                                updated = patternFeature.ModifyDefinition(data, ownerModel, null);
                            }
                            finally
                            {
                                try { data.ReleaseSelectionAccess(); } catch { }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine("[MAKE HOLE] Set D1Spacing failed: " + ex.Message);
                    }
                }
                detailMessage = ", cap nhat truc tiep buoc lo (Spacing)";
            }

            if (updated)
            {
                EnsureSufficientPatternInstances(ownerModel, patternFeature, currentLengthMm, pitchMm);
                trackedPatternSketchName = patternSketchName;
                trackedPatternFeatureName = SafeFeatureName(patternFeature);
                trackedPatternCountDimensionName = spacingDimensionName;
                trackedPatternLengthMm = currentLengthMm;
                trackedPatternPitchMm = pitchMm;
                trackedPatternLengthReference = lengthReference;
                trackedPatternLengthReferenceIsExpression = lengthReferenceIsExpression;
                RebuildEquationsAndModel(ownerModel);
                MessageBox.Show("Da update " + trackedPatternFeatureName + ".\r\nPitch=" +
                    pitchMm.ToString("0.###", CultureInfo.InvariantCulture) + " mm" + detailMessage + ".",
                    "Update Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                return true;
            }

            MessageBox.Show("Update Curve Pattern that bai.", "Update Hole", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
            return false;
        }

        private void EnsureSufficientPatternInstances(ModelDoc2 ownerModel, Feature patternFeature, double lengthMm, double pitchMm)
        {
            if (ownerModel == null || patternFeature == null || lengthMm <= 0.001 || pitchMm <= 0.001) return;
            try
            {
                var data = patternFeature.GetDefinition() as CurveDrivenPatternFeatureData;
                if (data == null || data.D1IsEqualSpaced) return;
                int needed = Math.Max(2, (int)Math.Ceiling(lengthMm / pitchMm) + 1);
                if (data.D1InstanceCount >= needed) return;
                if (data.AccessSelections(ownerModel, null))
                {
                    try
                    {
                        data.D1InstanceCount = needed;
                        patternFeature.ModifyDefinition(data, ownerModel, null);
                        Debug.WriteLine("[MAKE HOLE] Increased D1InstanceCount to " + needed + " for " + SafeFeatureName(patternFeature));
                    }
                    finally
                    {
                        try { data.ReleaseSelectionAccess(); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] EnsureSufficientPatternInstances failed: " + ex.Message);
            }
        }

        private void RebuildEquationsAndModel(ModelDoc2 ownerModel)
        {
            try
            {
                IEquationMgr equationManager = ownerModel.GetEquationMgr() as IEquationMgr;
                equationManager?.EvaluateAll();
            }
            catch { }
            try
            {
                ownerModel.EditRebuild3();
            }
            catch { }
        }

        private bool IsCurvePatternEqualSpaced(Feature patternFeature)
        {
            if (patternFeature == null) return true;
            try
            {
                var data = patternFeature.GetDefinition() as CurveDrivenPatternFeatureData;
                if (data != null) return data.D1IsEqualSpaced;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Read D1IsEqualSpaced failed: " + ex.Message);
            }
            return true;
        }

        private static double SafeDimensionSystemValue(Dimension dimension)
        {
            if (dimension == null) return double.NaN;
            try { return dimension.SystemValue; }
            catch { return double.NaN; }
        }

        private string ResolveCurvePatternTargetDimension(ModelDoc2 ownerModel, Feature patternFeature, bool wantCountDimension, out Dimension matchedDimension)
        {
            matchedDimension = null;
            if (patternFeature == null) return null;

            double expectedSpacingM = double.NaN;
            int expectedCount = -1;
            try
            {
                var patData = patternFeature.GetDefinition() as CurveDrivenPatternFeatureData;
                if (patData != null)
                {
                    expectedSpacingM = patData.D1Spacing;
                    expectedCount = patData.D1InstanceCount;
                }
            }
            catch { }

            var candidates = new List<Dimension>();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            Action<Dimension> addCandidate = dim =>
            {
                if (dim == null) return;
                string norm = GetEquationDimensionName(dim);
                if (!string.IsNullOrWhiteSpace(norm) && seenNames.Add(norm))
                    candidates.Add(dim);
            };

            try
            {
                for (DisplayDimension dd = patternFeature.GetFirstDisplayDimension() as DisplayDimension;
                    dd != null; dd = patternFeature.GetNextDisplayDimension(dd) as DisplayDimension)
                {
                    addCandidate(dd.GetDimension2(0) as Dimension);
                }
            }
            catch { }

            foreach (string paramName in new[] { "D1", "D2", "D3", "D4" })
            {
                try { addCandidate(patternFeature.Parameter(paramName) as Dimension); }
                catch { }
            }

            // Note: In SolidWorks CurvePattern, IDimension.GetType() can report InstanceCount (D1)
            // as swLinearDimension and Spacing (D3) as swDimensionTypeUnknown. Match against the
            // actual D1InstanceCount / D1Spacing values from CurveDrivenPatternFeatureData!
            Func<Dimension, bool> matchesTargetRole = dim =>
            {
                double val = SafeDimensionSystemValue(dim);
                if (double.IsNaN(val)) return false;
                if (wantCountDimension)
                {
                    if (expectedCount > 0 && Math.Abs(val - expectedCount) <= 1e-4)
                        return true;
                }
                else
                {
                    if (!double.IsNaN(expectedSpacingM) && expectedSpacingM > 1e-7 &&
                        Math.Abs(val - expectedSpacingM) <= Math.Max(1e-5, expectedSpacingM * 1e-4))
                        return true;
                }
                return false;
            };

            // Pass 1: dimension matching target role that ALREADY has an equation in EquationMgr.
            foreach (Dimension dim in candidates)
            {
                if (!matchesTargetRole(dim)) continue;
                string name = GetEquationDimensionName(dim);
                if (!string.IsNullOrWhiteSpace(FindEquationByLeftSide(ownerModel, name)))
                {
                    matchedDimension = dim;
                    return name;
                }
            }

            // Pass 2: dimension matching target role (even without an existing equation).
            foreach (Dimension dim in candidates)
            {
                if (!matchesTargetRole(dim)) continue;
                matchedDimension = dim;
                return GetEquationDimensionName(dim);
            }

            // Pass 3: existing equation on this pattern feature in EquationMgr.
            string featureEqDim = FindFeatureEquationDimensionName(ownerModel, SafeFeatureName(patternFeature));
            if (!string.IsNullOrWhiteSpace(featureEqDim))
            {
                foreach (Dimension dim in candidates)
                {
                    if (string.Equals(GetEquationDimensionName(dim), featureEqDim, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedDimension = dim;
                        break;
                    }
                }
                return featureEqDim;
            }

            // Pass 4: standard parameter fallback (D1 for count, D3/D2 for spacing).
            string[] fallbackPrefixes = wantCountDimension ? new[] { "D1@" } : new[] { "D3@", "D2@", "D1@" };
            foreach (string prefix in fallbackPrefixes)
            {
                foreach (Dimension dim in candidates)
                {
                    string name = GetEquationDimensionName(dim);
                    if (!string.IsNullOrWhiteSpace(name) && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedDimension = dim;
                        return name;
                    }
                }
            }

            if (candidates.Count > 0)
            {
                matchedDimension = candidates[0];
                return GetEquationDimensionName(candidates[0]);
            }
            return null;
        }

        private string FindFeatureEquationDimensionName(ModelDoc2 model, string featureName)
        {
            model = GetMakeHoleOwnerModel(model);
            if (model == null || string.IsNullOrWhiteSpace(featureName)) return null;
            string suffix = "@" + featureName;
            try
            {
                IEquationMgr equationMgr = model.GetEquationMgr() as IEquationMgr;
                int count = equationMgr?.GetCount() ?? 0;
                for (int i = 0; i < count; i++)
                {
                    string equation = Convert.ToString(equationMgr.Equation[i], CultureInfo.InvariantCulture);
                    string left = ExtractNormalizedEquationLeftSide(equation);
                    if (!string.IsNullOrWhiteSpace(left) && left.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                        return left;
                }
            }
            catch { }
            return null;
        }

        private bool TryUpdateSelectedPatternCountEquation(ModelDoc2 model, Feature patternFeature, string patternDimensionName, double pitchMm, string lengthReference, bool lengthReferenceIsExpression)
        {
            if (model == null || patternFeature == null || string.IsNullOrWhiteSpace(patternDimensionName) || string.IsNullOrWhiteSpace(lengthReference) || pitchMm <= 1E-06)
            {
                return false;
            }
            string text2 = BuildPatternCountEquation(patternDimensionName, lengthReference, pitchMm, lengthReferenceIsExpression);
            bool result = AddOrUpdateEquation(model, text2);
            Debug.WriteLine("[MAKE HOLE] Update selected pattern count equation. pattern=" + SafeFeatureName(patternFeature) + ", ok=" + result + ", pitch=" + pitchMm.ToString("0.###", CultureInfo.InvariantCulture) + "mm, equation=" + text2);
            return result;
        }

        private bool TryGetSelectedCurvePattern(ModelDoc2 activeModel, out ModelDoc2 ownerModel, out Feature patternFeature, out string error)
        {
            ownerModel = null;
            patternFeature = null;
            error = "Hay chon dung mot Curve Pattern can update.";

            if (activeModel == null)
            {
                return false;
            }

            // Critical safety gate: do not walk selection objects from a Drawing.
            // DIM MAT CAT changes drawing-view sketches/selections and SolidWorks can
            // emit selection callbacks during that transition. Those transient COM
            // objects are not valid Make Hole candidates.
            if (!TryResolveMakeHoleContext(activeModel, out ownerModel, out _))
            {
                error = "Make Hole Update chi ho tro trong Part, hoac Assembly khi dang Edit Component.";
                Debug.WriteLine("[MAKE HOLE SAFE] Pattern selection probe skipped: unsupported active document.");
                return false;
            }

            SelectionMgr selectionMgr = null;
            int selectedCount = 0;
            try
            {
                selectionMgr = activeModel.SelectionManager as SelectionMgr;
                selectedCount = selectionMgr?.GetSelectedObjectCount2(-1) ?? 0;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE SAFE] Read selection manager failed: " + ex.Message);
                return false;
            }

            List<Feature> selectedFeatures = new List<Feature>();
            for (int i = 1; i <= selectedCount; i++)
            {
                object selected = null;
                int selectedType = 0;
                try
                {
                    selectedType = selectionMgr.GetSelectedObjectType3(i, -1);
                    // Make Hole Update only accepts a Curve Pattern selected in
                    // FeatureManager. A selected model face must not be resolved
                    // through Face2.GetFeature on every selection notification.
                    if (selectedType == (int)swSelectType_e.swSelFACES)
                        continue;
                    selected = selectionMgr.GetSelectedObject6(i, -1);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("[MAKE HOLE SAFE] Read selected object failed. index=" + i + ", error=" + ex.Message);
                    continue;
                }

                Feature feature = null;
                try
                {
                    feature = TryGetSelectedFeature(activeModel, selectionMgr, selected, i);
                    if (feature == null && !ReferenceEquals(activeModel, ownerModel))
                    {
                        feature = TryGetSelectedFeature(ownerModel, selectionMgr, selected, i);
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("[MAKE HOLE SAFE] Resolve selected feature failed. index=" + i + ", error=" + ex.Message);
                    continue;
                }

                if (feature != null && !selectedFeatures.Any(item => string.Equals(SafeFeatureName(item), SafeFeatureName(feature), StringComparison.OrdinalIgnoreCase)))
                {
                    Debug.WriteLine("[MAKE HOLE] Update selection candidate. index=" + i + ", type=" + selectedType + ", feature=" + SafeFeatureName(feature));
                    selectedFeatures.Add(feature);
                }
            }

            if (selectedFeatures.Count != 1)
            {
                error = selectedFeatures.Count == 0
                    ? "Hay chon mot Curve Pattern tren cay FeatureManager."
                    : "Dang chon nhieu feature. Hay chi chon mot Curve Pattern can update.";
                return false;
            }

            if (!IsCurvePatternFeature(selectedFeatures[0]))
            {
                error = "Feature da chon khong phai Curve Pattern.";
                return false;
            }

            patternFeature = selectedFeatures[0];
            return true;
        }

        private bool IsCurvePatternFeature(Feature feature)
        {
            if (feature == null)
            {
                return false;
            }
            string typeName = "";
            try
            {
                typeName = feature.GetTypeName2() ?? "";
            }
            catch
            {
            }
            bool result = typeName.IndexOf("CurvePattern", StringComparison.OrdinalIgnoreCase) >= 0
                || typeName.IndexOf("CurveDrivenPattern", StringComparison.OrdinalIgnoreCase) >= 0
                || (typeName.IndexOf("Curve", StringComparison.OrdinalIgnoreCase) >= 0 && typeName.IndexOf("Pattern", StringComparison.OrdinalIgnoreCase) >= 0);
            Debug.WriteLine("[MAKE HOLE] Validate selected pattern. feature=" + SafeFeatureName(feature) + ", type=" + typeName + ", valid=" + result);
            return result;
        }

        private static string NormalizeEquationDimensionName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string text = raw.Trim().Trim('"').Trim();
            int firstAt = text.IndexOf('@');
            if (firstAt > 0)
            {
                int secondAt = text.IndexOf('@', firstAt + 1);
                if (secondAt > firstAt)
                    text = text.Substring(0, secondAt);
            }
            return text.Trim();
        }

        private static string ExtractNormalizedEquationLeftSide(string equation)
        {
            if (string.IsNullOrWhiteSpace(equation)) return null;
            int eqIndex = equation.IndexOf('=');
            if (eqIndex <= 0) return null;
            return NormalizeEquationDimensionName(equation.Substring(0, eqIndex));
        }

        private string FindEquationByLeftSide(ModelDoc2 model, string dimensionName)
        {
            model = GetMakeHoleOwnerModel(model);
            string normalizedTarget = NormalizeEquationDimensionName(dimensionName);
            if (model == null || string.IsNullOrWhiteSpace(normalizedTarget))
            {
                return null;
            }
            try
            {
                IEquationMgr equationMgr = model.GetEquationMgr() as IEquationMgr;
                int count = equationMgr?.GetCount() ?? 0;
                for (int i = 0; i < count; i++)
                {
                    string equation = Convert.ToString(equationMgr.Equation[i], CultureInfo.InvariantCulture);
                    string leftNormalized = ExtractNormalizedEquationLeftSide(equation);
                    if (!string.IsNullOrWhiteSpace(leftNormalized) &&
                        string.Equals(leftNormalized, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                    {
                        Debug.WriteLine("[MAKE HOLE] Selected pattern equation found: " + equation);
                        return equation;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Read selected pattern equation failed: " + ex.Message);
            }
            return null;
        }

        private bool TryParsePatternLengthReference(string equation, out string lengthReference, out bool lengthReferenceIsExpression)
        {
            lengthReference = null;
            lengthReferenceIsExpression = false;
            if (string.IsNullOrWhiteSpace(equation))
            {
                return false;
            }
            int start = equation.IndexOf("IIF", StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                return false;
            }
            start += "IIF".Length;
            int end = equation.IndexOf("/", start, StringComparison.OrdinalIgnoreCase);
            if (end <= start)
            {
                return false;
            }
            string token = equation.Substring(start, end - start).Trim();
            while (token.StartsWith("(", StringComparison.Ordinal))
            {
                token = token.Substring(1).TrimStart();
            }
            if (token.StartsWith("\"", StringComparison.Ordinal))
            {
                lengthReference = token.Substring(1).Trim().TrimEnd('"').Trim();
                lengthReferenceIsExpression = false;
                bool validReference = !string.IsNullOrWhiteSpace(lengthReference);
                Debug.WriteLine("[MAKE HOLE] Parsed dynamic pattern length reference. valid=" + validReference + ", reference=" + (lengthReference ?? ""));
                return validReference;
            }
            if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var numericLength) && numericLength > 0.001)
            {
                lengthReference = numericLength.ToString("0.###", CultureInfo.InvariantCulture);
                lengthReferenceIsExpression = true;
                Debug.WriteLine("[MAKE HOLE] Parsed fixed pattern length=" + lengthReference + "mm");
                return true;
            }
            Debug.WriteLine("[MAKE HOLE] Parse pattern length reference failed. token=" + token + ", equation=" + equation);
            return false;
        }

        private double GetSelectedPatternPathLengthMm(ModelDoc2 model, Feature patternFeature, out string sketchName)
        {
            sketchName = null;
            if (model == null || patternFeature == null)
            {
                return 0.0;
            }
            double parentSketchLengthMm = GetPatternParentSketchLengthMm(patternFeature, out sketchName);
            if (parentSketchLengthMm > 0.001)
            {
                Debug.WriteLine("[MAKE HOLE] Selected pattern path from parent sketch=" + parentSketchLengthMm.ToString("0.###", CultureInfo.InvariantCulture) + "mm, pattern=" + SafeFeatureName(patternFeature) + ", sketch=" + (sketchName ?? ""));
                return parentSketchLengthMm;
            }
            try
            {
                var patData = patternFeature.GetDefinition() as CurveDrivenPatternFeatureData;
                if (patData != null && patData.AccessSelections(model, null))
                {
                    try
                    {
                        double dirLengthMm = GetPatternPathObjectLengthMm(patData.D1Direction, out var dirSketchName);
                        if (dirLengthMm > 0.001)
                        {
                            sketchName = dirSketchName;
                            Debug.WriteLine("[MAKE HOLE] Selected pattern path from D1Direction=" + dirLengthMm.ToString("0.###", CultureInfo.InvariantCulture) + "mm, sketch=" + (sketchName ?? ""));
                            return dirLengthMm;
                        }
                    }
                    finally
                    {
                        try { patData.ReleaseSelectionAccess(); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Read D1Direction length failed: " + ex.Message);
            }
            if (string.Equals(trackedPatternFeatureName, SafeFeatureName(patternFeature), StringComparison.OrdinalIgnoreCase))
            {
                sketchName = trackedPatternSketchName;
                return GetCurrentTrackedPatternLengthMm(model);
            }
            Debug.WriteLine("[MAKE HOLE] Cannot resolve parent sketch for selected pattern=" + SafeFeatureName(patternFeature));
            return 0.0;
        }

        private double GetPatternParentSketchLengthMm(Feature patternFeature, out string sketchName)
        {
            sketchName = null;
            if (patternFeature == null)
            {
                return 0.0;
            }
            double bestLengthMm = 0.0;
            try
            {
                object parentsObject = patternFeature.GetParents();
                if (!(parentsObject is Array parents))
                {
                    Debug.WriteLine("[MAKE HOLE] Pattern parents unavailable. pattern=" + SafeFeatureName(patternFeature));
                    return 0.0;
                }
                foreach (object parentObject in parents)
                {
                    Feature parentFeature = parentObject as Feature;
                    if (parentFeature == null)
                    {
                        continue;
                    }
                    Sketch parentSketch = null;
                    try
                    {
                        parentSketch = parentFeature.GetSpecificFeature2() as Sketch;
                    }
                    catch
                    {
                    }
                    if (parentSketch == null)
                    {
                        string parentType = "";
                        try
                        {
                            parentType = parentFeature.GetTypeName2() ?? "";
                        }
                        catch
                        {
                        }
                        Debug.WriteLine("[MAKE HOLE] Pattern parent is not sketch. name=" + SafeFeatureName(parentFeature) + ", type=" + parentType);
                        continue;
                    }
                    SketchSegment longestSegment = FindLongestSketchSegment(GetUsableSketchSegments(parentSketch));
                    double candidateLengthMm = GetSketchSegmentApproxLength(longestSegment) * 1000.0;
                    Debug.WriteLine("[MAKE HOLE] Pattern parent sketch candidate. name=" + SafeFeatureName(parentFeature) + ", length=" + candidateLengthMm.ToString("0.###", CultureInfo.InvariantCulture) + "mm");
                    if (candidateLengthMm > bestLengthMm)
                    {
                        bestLengthMm = candidateLengthMm;
                        sketchName = SafeFeatureName(parentFeature);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Read pattern parents failed: " + ex.Message);
            }
            return bestLengthMm;
        }

        private double GetPatternPathObjectLengthMm(object pathObject, out string sketchName)
        {
            sketchName = null;
            if (pathObject == null)
            {
                return 0.0;
            }
            if (pathObject is Array array)
            {
                double total = 0.0;
                foreach (object item in array)
                {
                    total += GetPatternPathObjectLengthMm(item, out var itemSketchName);
                    if (string.IsNullOrWhiteSpace(sketchName))
                    {
                        sketchName = itemSketchName;
                    }
                }
                return total;
            }
            if (pathObject is SketchSegment segment)
            {
                try
                {
                    Sketch sketch = segment.GetSketch() as Sketch;
                    Feature sketchFeature = sketch as Feature;
                    sketchName = SafeFeatureName(sketchFeature);
                }
                catch
                {
                }
                return GetSketchSegmentApproxLength(segment) * 1000.0;
            }
            Feature feature = pathObject as Feature ?? TryGetFeatureFromSelection(pathObject);
            if (feature != null)
            {
                try
                {
                    Sketch sketch = feature.GetSpecificFeature2() as Sketch;
                    SketchSegment longestSegment = FindLongestSketchSegment(GetUsableSketchSegments(sketch));
                    sketchName = SafeFeatureName(feature);
                    return GetSketchSegmentApproxLength(longestSegment) * 1000.0;
                }
                catch
                {
                }
            }
            return 0.0;
        }

        private Feature FindTrackedPatternFeature(ModelDoc2 model)
        {
            model = GetMakeHoleOwnerModel(model);
            if (model == null)
            {
                return null;
            }
            Feature result = null;
            try
            {
                for (Feature feature = model.FirstFeature() as Feature; feature != null; feature = feature.GetNextFeature() as Feature)
                {
                    string a = SafeFeatureName(feature);
                    if (!string.IsNullOrWhiteSpace(trackedPatternFeatureName) && string.Equals(a, trackedPatternFeatureName, StringComparison.OrdinalIgnoreCase))
                    {
                        return feature;
                    }
                    if (string.Equals(a, "TAI_MAKE_HOLE_PATTERN", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "TAI_MAKE_HOLE_PATTERN_DEF", StringComparison.OrdinalIgnoreCase))
                    {
                        result = feature;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Find tracked pattern feature failed: " + ex.Message);
            }
            return result;
        }

        private Feature FindFeatureByName(ModelDoc2 model, string featureName)
        {
            model = GetMakeHoleOwnerModel(model);
            if (model == null || string.IsNullOrWhiteSpace(featureName))
            {
                return null;
            }
            try
            {
                for (Feature feature = model.FirstFeature() as Feature; feature != null; feature = feature.GetNextFeature() as Feature)
                {
                    if (string.Equals(SafeFeatureName(feature), featureName, StringComparison.OrdinalIgnoreCase))
                    {
                        return feature;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Find feature by name failed: " + ex.Message);
            }
            return null;
        }

        private Feature TryGetFeatureFromSelection(object selected)
        {
            if (selected == null)
            {
                return null;
            }
            if (selected is Feature feature)
            {
                return feature;
            }
            if (selected is Face2 face2)
            {
                try
                {
                    Feature feat = face2.GetFeature() as Feature;
                    if (feat != null)
                    {
                        Debug.WriteLine("[MAKE HOLE] Selection feature from Face2.GetFeature: " + SafeFeatureName(feat));
                        return feat;
                    }
                }
                catch
                {
                }
            }
            if (selected is Edge edge)
            {
                try
                {
                    if (edge.GetTwoAdjacentFaces2() is object[] faces && faces.Length > 0 && faces[0] is Face2 f2)
                    {
                        Feature feat = f2.GetFeature() as Feature;
                        if (feat != null)
                        {
                            return feat;
                        }
                    }
                }
                catch
                {
                }
            }
            if (selected is SketchSegment segment)
            {
                try
                {
                    Sketch sk = segment.GetSketch() as Sketch;
                    if (sk is Feature skFeat)
                    {
                        return skFeat;
                    }
                }
                catch
                {
                }
            }
            if (selected is Sketch sketch)
            {
                if (sketch is Feature skFeat)
                {
                    return skFeat;
                }
            }
            return null;
        }

        private string SafeFeatureName(Feature feature)
        {
            if (feature == null)
            {
                return "";
            }
            try
            {
                return feature.Name ?? "";
            }
            catch
            {
                return "";
            }
        }

        private double[] TryGetSelectionPoint(SelectionMgr selectionMgr, int index, object selected, int type)
        {
            if (selectionMgr != null)
            {
                try
                {
                    double[] array = selectionMgr.GetSelectionPoint2(index, -1) as double[];
                    if (IsPoint(array))
                    {
                        return array;
                    }
                }
                catch
                {
                }
                try
                {
                    double[] array2 = selectionMgr.GetSelectionPoint(index) as double[];
                    if (IsPoint(array2))
                    {
                        return array2;
                    }
                }
                catch
                {
                }
            }
            return TryGetSelectionPoint(selected, type);
        }
        private double[] TryGetSelectionPoint(object selected, int type)
        {
            if (selected is Vertex vertex)
            {
                return vertex.GetPoint() as double[];
            }
            if (selected is SketchPoint sketchPoint)
            {
                return new double[3] { sketchPoint.X, sketchPoint.Y, sketchPoint.Z };
            }
            if (selected is RefPoint refPoint)
            {
                try
                {
                    double[] array = (refPoint.GetRefPoint() as MathPoint)?.ArrayData as double[];
                    if (IsPoint(array))
                    {
                        return array;
                    }
                }
                catch
                {
                }
            }
            if (selected is Feature feature)
            {
                try
                {
                    if (feature.GetSpecificFeature2() is RefPoint specificRefPoint)
                    {
                        double[] array2 = (specificRefPoint.GetRefPoint() as MathPoint)?.ArrayData as double[];
                        if (IsPoint(array2))
                        {
                            return array2;
                        }
                    }
                }
                catch
                {
                }
            }
            return null;
        }

        private bool TryGetRepairHoleCenter(SelectionInfo selection, MakeHoleOptions options, out double[] center, out double diameterM)
        {
            center = null;
            diameterM = ((options != null && options.DiameterMm > 0.0) ? (options.DiameterMm / 1000.0) : 0.0042);
            if (selection == null)
            {
                return false;
            }
            if (TryGetCircularEdgeData(selection.Edge, out var center2, out var radius))
            {
                center = center2;
                if (radius > 1E-06)
                {
                    diameterM = radius * 2.0;
                }
                Debug.WriteLine("[REPAIR HOLE] center from circular edge. diameterMm=" + (diameterM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture));
                return true;
            }
            if (IsPoint(selection.SidePoint))
            {
                center = selection.SidePoint;
                Debug.WriteLine("[REPAIR HOLE] center from selected point. diameterMm=" + (diameterM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture));
                return true;
            }
            if (TryGetEdgeGeometry(selection.Edge, out var geometry))
            {
                center = geometry.Mid;
                Debug.WriteLine("[REPAIR HOLE] center from edge midpoint. diameterMm=" + (diameterM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture));
                return true;
            }
            return false;
        }

        private bool TryGetCircularEdgeData(Edge edge, out double[] center, out double radius)
        {
            center = null;
            radius = 0.0;
            if (!(edge?.GetCurve() is Curve curve))
            {
                return false;
            }
            try
            {
                bool flag = false;
                try
                {
                    flag = curve.IsCircle();
                }
                catch
                {
                }
                if (!flag)
                {
                    return false;
                }
                if (!(curve.CircleParams is double[] array) || array.Length < 7)
                {
                    return false;
                }
                center = new double[3]
                {
                array[0],
                array[1],
                array[2]
                };
                radius = Math.Abs(array[6]);
                return IsPoint(center) && radius > 1E-06;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE] circular edge read failed: " + ex.Message);
                return false;
            }
        }

        private Face2 GetRepairHoleFace(SelectionInfo selection)
        {
            if (selection == null)
            {
                return null;
            }
            if (IsPlanarFace(selection.Face))
            {
                return selection.Face;
            }
            List<Face2> planarAdjacentFaces = GetPlanarAdjacentFaces(selection.Edge);
            if (planarAdjacentFaces.Count > 0)
            {
                return planarAdjacentFaces[0];
            }
            return GetFirstAdjacentFace(selection.Edge);
        }

        private double[] GetClosestPointOnFace(Face2 face, double[] point)
        {
            if (!IsPoint(point))
            {
                return point;
            }
            try
            {
                if (face.GetClosestPointOn(point[0], point[1], point[2]) is double[] array && array.Length >= 3)
                {
                    return new double[3]
                    {
                    array[0],
                    array[1],
                    array[2]
                    };
                }
            }
            catch
            {
            }
            return point;
        }

        private bool TryGetFaceNormalAtPoint(Face2 face, double[] point, out double[] normal)
        {
            normal = null;
            if (!(face?.GetSurface() is Surface surface))
            {
                return false;
            }
            try
            {
                if (surface.IsPlane() && surface.PlaneParams is double[] array && array.Length >= 6)
                {
                    // ISurface.PlaneParams: normal XYZ, then root point XYZ (meters).
                    normal = Normalize(new double[3]
                    {
                    array[0],
                    array[1],
                    array[2]
                    });
                    if (normal != null)
                    {
                        return true;
                    }
                }
            }
            catch
            {
            }
            try
            {
                if (face.GetClosestPointOn(point[0], point[1], point[2]) is double[] array2 && array2.Length >= 5 && surface.Evaluate(array2[3], array2[4], 1, 1) is double[] array3 && array3.Length >= 9)
                {
                    double[] left = new double[3]
                    {
                    array3[3],
                    array3[4],
                    array3[5]
                    };
                    double[] right = new double[3]
                    {
                    array3[6],
                    array3[7],
                    array3[8]
                    };
                    normal = Normalize(Cross(left, right));
                    if (normal != null)
                    {
                        return true;
                    }
                }
            }
            catch
            {
            }
            try
            {
                if (surface.EvaluateAtPoint(point[0], point[1], point[2]) is double[] array4 && array4.Length >= 6)
                {
                    normal = Normalize(new double[3]
                    {
                    array4[3],
                    array4[4],
                    array4[5]
                    });
                    if (normal != null)
                    {
                        return true;
                    }
                }
            }
            catch
            {
            }
            try
            {
                double[] vector = face.Normal as double[];
                normal = Normalize(vector);
                return normal != null;
            }
            catch
            {
                return false;
            }
        }

        private bool TryGetEdgeGeometry(Edge edge, out EdgeGeometry geometry)
        {
            geometry = null;
            if (!(edge?.GetCurve() is Curve curve))
            {
                return false;
            }
            double Start = 0.0;
            double End = 0.0;
            double[] array = null;
            double[] array2 = null;
            try
            {
                CurveParamData curveParams = edge.GetCurveParams3();
                if (curveParams != null)
                {
                    Start = curveParams.UMinValue;
                    End = curveParams.UMaxValue;
                    array = curveParams.StartPoint as double[];
                    array2 = curveParams.EndPoint as double[];
                }
            }
            catch
            {
            }
            if (!IsPoint(array) || !IsPoint(array2))
            {
                Vertex vertex = edge.GetStartVertex() as Vertex;
                Vertex vertex2 = edge.GetEndVertex() as Vertex;
                array = vertex?.GetPoint() as double[];
                array2 = vertex2?.GetPoint() as double[];
            }
            if (!IsPoint(array) || !IsPoint(array2))
            {
                if (!curve.GetEndParams(out Start, out End, out var _, out var _))
                {
                    return false;
                }
                array = curve.Evaluate(Start) as double[];
                array2 = curve.Evaluate(End) as double[];
            }
            if (!IsPoint(array) || !IsPoint(array2))
            {
                return false;
            }
            double[] array3 = Normalize(Subtract(array2, array));
            if (array3 == null)
            {
                return false;
            }
            geometry = new EdgeGeometry
            {
                Curve = curve,
                StartParam = Start,
                EndParam = End,
                Start = array,
                End = array2,
                Mid = Scale(Add(array, array2), 0.5),
                Direction = array3,
                Length = Distance(array, array2)
            };
            return geometry.Length > 0.001;
        }

        private double[] GetCurvePointOrDefault(Curve curve, double param, double[] fallback)
        {
            try
            {
                double[] array = curve?.Evaluate(param) as double[];
                if (IsPoint(array))
                {
                    return new double[3]
                    {
                    array[0],
                    array[1],
                    array[2]
                    };
                }
            }
            catch
            {
            }
            return fallback;
        }

        private Face2 GetFirstAdjacentFace(Edge edge)
        {
            if (edge == null)
            {
                return null;
            }
            try
            {
                object twoAdjacentFaces = edge.GetTwoAdjacentFaces2();
                if (twoAdjacentFaces is Array array)
                {
                    foreach (object item in array)
                    {
                        if (item is Face2 result)
                        {
                            return result;
                        }
                    }
                }
                if (twoAdjacentFaces is Face2 result2)
                {
                    return result2;
                }
            }
            catch
            {
            }
            return null;
        }

        private OffsetPath BuildOffsetPath(EdgeGeometry edge, Face2 face, double[] fallbackNormal, double[] sidePoint, MakeHoleOptions options)
        {
            double num = options.LeftOffsetMm / 1000.0;
            double num2 = options.RightOffsetMm / 1000.0;
            double num3 = options.PitchMm / 1000.0;
            double num4 = options.EdgeOffsetMm / 1000.0;
            List<double[]> list = SampleCurve(edge, 96);
            if (list.Count < 2)
            {
                return null;
            }
            double num5 = 1.0;
            double[] offsetReferencePoint = GetOffsetReferencePoint(face, sidePoint);
            if (offsetReferencePoint != null)
            {
                int index = list.Count / 2;
                double[] sampleTangent = GetSampleTangent(list, index);
                if (!TryGetFaceNormalAtPoint(face, list[index], out var normal))
                {
                    normal = fallbackNormal;
                }
                double[] array = Normalize(Cross(normal, sampleTangent));
                if (array != null)
                {
                    double num6 = Dot(Subtract(offsetReferencePoint, list[index]), array);
                    if (num6 < 0.0)
                    {
                        num5 = -1.0;
                    }
                    Debug.WriteLine("[MAKE HOLE] Curve offset side resolved. from=" + ((sidePoint != null) ? "selected point" : "face center") + ", sign=" + num5.ToString("0", CultureInfo.InvariantCulture));
                }
            }
            List<double[]> list2 = new List<double[]>();
            for (int i = 0; i < list.Count; i++)
            {
                double[] sampleTangent2 = GetSampleTangent(list, i);
                if (!TryGetFaceNormalAtPoint(face, list[i], out var normal2))
                {
                    normal2 = fallbackNormal;
                }
                double[] array2 = Normalize(Cross(normal2, sampleTangent2));
                if (array2 != null)
                {
                    list2.Add(Add(list[i], Scale(array2, num4 * num5)));
                }
            }
            if (list2.Count < 2)
            {
                return null;
            }
            List<double> list3 = BuildCumulativeLengths(list2);
            double num7 = list3[list3.Count - 1];
            double num8 = num7 - num - num2;
            if (num8 <= 0.001 || num3 <= 1E-06)
            {
                return null;
            }
            int num9 = Math.Max(2, (int)Math.Ceiling(num8 / num3) + 1);
            double num10 = ((num9 > 1) ? (num8 / (double)(num9 - 1)) : 0.0);
            OffsetPath offsetPath = new OffsetPath();
            offsetPath.Points.AddRange(list2);
            for (int j = 0; j < num9; j++)
            {
                double distance = num + num10 * (double)j;
                double[] array3 = InterpolateByDistance(list2, list3, distance);
                if (array3 != null)
                {
                    offsetPath.HolePoints.Add(array3);
                }
            }
            return offsetPath;
        }

        private List<double[]> SampleCurve(EdgeGeometry edge, int count)
        {
            List<double[]> list = new List<double[]>();
            if (edge?.Curve == null || count < 2)
            {
                return list;
            }
            for (int i = 0; i < count; i++)
            {
                double num = ((count == 1) ? 0.0 : ((double)i / (double)(count - 1)));
                double parameter = edge.StartParam + (edge.EndParam - edge.StartParam) * num;
                double[] array = edge.Curve.Evaluate(parameter) as double[];
                if (IsPoint(array))
                {
                    list.Add(new double[3]
                    {
                    array[0],
                    array[1],
                    array[2]
                    });
                }
            }
            return list;
        }

        private double[] GetOffsetReferencePoint(Face2 face, double[] sidePoint)
        {
            if (IsPoint(sidePoint))
            {
                return sidePoint;
            }
            if (face == null)
            {
                return null;
            }
            double[] center;
            if (TryGetFaceTessellationCentroid(face, out center) && IsPoint(center))
            {
                return center;
            }
            FacePlaneFrame planeFrame = CreateFacePlaneFrame(face);
            if (TryGetFaceBoxCenter(face, planeFrame, out center) && IsPoint(center))
            {
                return center;
            }
            return null;
        }

        private List<double> BuildCumulativeLengths(List<double[]> points)
        {
            List<double> list = new List<double>();
            double num = 0.0;
            list.Add(num);
            for (int i = 1; i < points.Count; i++)
            {
                num += Distance(points[i - 1], points[i]);
                list.Add(num);
            }
            return list;
        }

        private double[] InterpolateByDistance(List<double[]> points, List<double> cumulative, double distance)
        {
            if (points == null || cumulative == null || points.Count == 0 || cumulative.Count != points.Count)
            {
                return null;
            }
            if (distance <= 0.0)
            {
                return points[0];
            }
            double num = cumulative[cumulative.Count - 1];
            if (distance >= num)
            {
                return points[points.Count - 1];
            }
            for (int i = 1; i < points.Count; i++)
            {
                if (!(cumulative[i] < distance))
                {
                    double num2 = cumulative[i] - cumulative[i - 1];
                    if (num2 <= 1E-07)
                    {
                        return points[i];
                    }
                    double scale = (distance - cumulative[i - 1]) / num2;
                    return Add(points[i - 1], Scale(Subtract(points[i], points[i - 1]), scale));
                }
            }
            return points[points.Count - 1];
        }

        private double[] GetSampleTangent(List<double[]> points, int index)
        {
            if (points == null || points.Count < 2)
            {
                return null;
            }
            if (index <= 0)
            {
                return Normalize(Subtract(points[1], points[0]));
            }
            if (index >= points.Count - 1)
            {
                return Normalize(Subtract(points[points.Count - 1], points[points.Count - 2]));
            }
            return Normalize(Subtract(points[index + 1], points[index - 1]));
        }

        private bool CreateOffsetPreview3DSketch(ModelDoc2 model, OffsetPath path, out Sketch activeSketch, out List<SketchSegment> segments, bool createLengthDimension, out string lengthDimensionName)
        {
            activeSketch = null;
            segments = new List<SketchSegment>();
            lengthDimensionName = null;
            if (model == null || path == null || path.Points.Count < 2)
            {
                return false;
            }
            model.ClearSelection2(All: true);
            model.SketchManager.Insert3DSketch(UpdateEditRebuild: true);
            activeSketch = GetActiveSketch(model);
            for (int i = 1; i < path.Points.Count; i++)
            {
                double[] array = path.Points[i - 1];
                double[] array2 = path.Points[i];
                model.SketchManager.CreateLine(array[0], array[1], array[2], array2[0], array2[1], array2[2]);
            }
            foreach (double[] holePoint in path.HolePoints)
            {
                model.SketchManager.CreatePoint(holePoint[0], holePoint[1], holePoint[2]);
            }
            segments = GetSketchSegments(activeSketch);
            if (createLengthDimension && segments.Count > 0)
            {
                lengthDimensionName = TryCreateCurveLengthDimension(model, segments);
            }
            model.SketchManager.Insert3DSketch(UpdateEditRebuild: true);
            return segments.Count > 0;
        }

        private bool CreateOffsetOnSurfaceSketch(ModelDoc2 model, Face2 face, Edge edge, Feature seedFeature, EdgeGeometry edgeGeometry, double[] sidePoint, MakeHoleOptions options, out int pointCount, out string message)
        {
            pointCount = 0;
            message = "";
            if (model == null || edge == null)
            {
                message = "Hay chon 1 edge truoc.";
                return false;
            }
            double num = options.EdgeOffsetMm / 1000.0;
            if (num <= 0.0)
            {
                message = "Dim Edge X phai lon hon 0.";
                return false;
            }
            if (face == null)
            {
                face = GetFirstAdjacentFace(edge);
            }
            for (int i = 0; i < 2; i++)
            {
                bool reverse = i == 1;
                if (TryCreateOffsetOnSurfaceAttempt(model, face, edge, seedFeature, edgeGeometry, options, num, reverse, chain: true, out pointCount) || TryCreateOffsetOnSurfaceAttempt(model, face, edge, seedFeature, edgeGeometry, options, num, reverse, chain: false, out pointCount))
                {
                    return true;
                }
            }
            message = "Khong tao duoc Offset Curve bang SolidWorks native. Hay kiem tra edge va Dim Edge X.";
            return false;
        }

        private bool TryCreateSampledOffsetSketch(ModelDoc2 model, Face2 face, EdgeGeometry edgeGeometry, double[] sidePoint, Feature seedFeature, MakeHoleOptions options, out int pointCount, out string message)
        {
            pointCount = 0;
            message = "";
            if (model == null || edgeGeometry == null || face == null)
            {
                return false;
            }
            if (!TryGetFaceNormalAtPoint(face, edgeGeometry.Mid, out var normal))
            {
                message = "Khong lay duoc phap tuyen mat de tu tinh offset.";
                return false;
            }
            OffsetPath offsetPath = BuildOffsetPath(edgeGeometry, face, normal, sidePoint, options);
            if (offsetPath == null || offsetPath.Points.Count < 2 || offsetPath.HolePoints.Count == 0)
            {
                message = "Khong tu tinh duoc duong offset. Hay kiem tra Dim Edge X/Pitch.";
                return false;
            }
            bool circleFallback = string.Equals(options.HoleType, "Circle", StringComparison.OrdinalIgnoreCase);
            if (!CreateOffsetPreview3DSketch(model, offsetPath, out var activeSketch, out var segments, circleFallback, out var precreatedLengthDim))
            {
                message = "Khong tao duoc 3D sketch offset fallback.";
                return false;
            }
            pointCount = offsetPath.HolePoints.Count;
            Debug.WriteLine("[MAKE HOLE] Sampled offset fallback ok. points=" + offsetPath.Points.Count + ", holePoints=" + offsetPath.HolePoints.Count + ", patternSegments=" + segments.Count);
            if (circleFallback)
            {
                TryCreatePatternDirectionPreview(model, face, GetOffsetPathDirectionGeometry(offsetPath.Points, edgeGeometry));
                BeginHybridHoleWizard(model, face, activeSketch, segments, pointCount, options, precreatedPatternLengthDimensionName: precreatedLengthDim);
            }
            return true;
        }

        private Face2 GetLargestPlanarAdjacentFace(Edge edge)
        {
            if (edge == null)
            {
                return null;
            }
            Face2 face = null;
            double num = -1.0;
            try
            {
                if (!(edge.GetTwoAdjacentFaces2() is Array array))
                {
                    return null;
                }
                foreach (object item in array)
                {
                    Face2 face2 = item as Face2;
                    Surface surface = face2?.GetSurface() as Surface;
                    if (face2 != null && surface != null && surface.IsPlane())
                    {
                        double area = face2.GetArea();
                        if (area > num)
                        {
                            num = area;
                            face = face2;
                        }
                    }
                }
            }
            catch
            {
            }
            Debug.WriteLine("[MAKE HOLE] Line Edge planar face. found=" + (face != null) + ", area=" + ((num < 0.0) ? "n/a" : ((num * 1000000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm2")));
            return face;
        }

        private List<Face2> GetPlanarAdjacentFaces(Edge edge)
        {
            List<Face2> list = new List<Face2>();
            if (edge == null)
            {
                return list;
            }
            try
            {
                if (edge.GetTwoAdjacentFaces2() is Array array)
                {
                    foreach (object item in array)
                    {
                        Face2 face = item as Face2;
                        if (IsPlanarFace(face) && !list.Contains(face))
                        {
                            list.Add(face);
                        }
                    }
                }
            }
            catch
            {
            }
            Face2 firstAdjacentFace = GetFirstAdjacentFace(edge);
            if (IsPlanarFace(firstAdjacentFace) && !list.Contains(firstAdjacentFace))
            {
                list.Add(firstAdjacentFace);
            }
            return list;
        }

        private bool IsPlanarFace(Face2 face)
        {
            try
            {
                return face?.GetSurface() is Surface surface && surface.IsPlane();
            }
            catch
            {
                return false;
            }
        }

        private void AddPlanarOffsetFaceCandidate(List<Face2> faces, Face2 face)
        {
            if (faces == null || !IsPlanarFace(face))
            {
                return;
            }
            foreach (Face2 item in faces)
            {
                if (IsSameComObject(item, face))
                {
                    return;
                }
            }
            faces.Add(face);
        }

        private bool CreateStraightEdgeOffsetSketch(ModelDoc2 model, Face2 face, Edge edge, Feature seedFeature, EdgeGeometry edgeGeometry, double[] sidePoint, MakeHoleOptions options, bool requireStraightLine, out int pointCount, out string message)
        {
            pointCount = 0;
            message = "";
            if (model == null || edge == null || edgeGeometry == null)
            {
                message = "Hay chon 1 line edge truoc.";
                return false;
            }
            bool flag = false;
            try
            {
                flag = edgeGeometry.Curve != null && edgeGeometry.Curve.IsLine();
            }
            catch
            {
            }
            if (requireStraightLine && !flag)
            {
                message = "Direction Line Flow chi dung cho edge thang.";
                return false;
            }
            double num = options.EdgeOffsetMm / 1000.0;
            Debug.WriteLine("[MAKE HOLE] Line Edge input Dim Edge X=" + options.EdgeOffsetMm.ToString("0.###", CultureInfo.InvariantCulture) + "mm");
            if (num <= 0.0)
            {
                message = "Dim Edge X phai lon hon 0.";
                return false;
            }
            if (!TryResolveStraightEdgeOffset(face, edge, edgeGeometry, sidePoint, num, out face, out var signedDistance))
            {
                if (!IsPlanarFace(face))
                {
                    Face2 largestPlanarAdjacentFace = GetLargestPlanarAdjacentFace(edge);
                    if (largestPlanarAdjacentFace != null)
                    {
                        face = largestPlanarAdjacentFace;
                    }
                    else if (face == null)
                    {
                        face = GetFirstAdjacentFace(edge);
                    }
                }
                if (!IsPlanarFace(face))
                {
                    message = (requireStraightLine ? "Line Flow can mat phang va edge thang. Voi mat cong hay chon Curve Flow." : "Spline Flow can spline/curve tren mat phang. Voi mat cong hay chon Curve Flow.");
                    return false;
                }
                signedDistance = GetStraightOffsetDistance(face, edgeGeometry, num);
            }
            return TryCreateStraightEdgeOffsetAttempt(model, face, edge, edgeGeometry, seedFeature, options, signedDistance, requireStraightLine, out pointCount, out message);
        }

        private bool TryResolveStraightEdgeOffset(Face2 preferredFace, Edge edge, EdgeGeometry edgeGeometry, double[] sidePoint, double distance, out Face2 face, out double signedDistance)
        {
            face = null;
            signedDistance = distance;
            if (edge == null || edgeGeometry == null || distance <= 0.0)
            {
                return false;
            }
            List<Face2> list = new List<Face2>();
            AddPlanarOffsetFaceCandidate(list, preferredFace);
            foreach (Face2 planarAdjacentFace in GetPlanarAdjacentFaces(edge))
            {
                AddPlanarOffsetFaceCandidate(list, planarAdjacentFace);
            }
            AddPlanarOffsetFaceCandidate(list, GetLargestPlanarAdjacentFace(edge));
            Debug.WriteLine("[MAKE HOLE] Line Edge offset face candidates=" + list.Count + ", preferredPlanar=" + IsPlanarFace(preferredFace));
            double num = double.MaxValue;
            double num2 = 0.0;
            foreach (Face2 item in list)
            {
                if (!TryGetFaceNormalAtPoint(item, edgeGeometry.Mid, out var normal))
                {
                    continue;
                }
                double[] array = Normalize(Cross(normal, edgeGeometry.Direction));
                if (array == null)
                {
                    continue;
                }
                double num3 = 0.0;
                double[] offsetReferencePoint = GetOffsetReferencePoint(item, sidePoint);
                if (offsetReferencePoint != null)
                {
                    double num4 = Dot(Subtract(offsetReferencePoint, edgeGeometry.Mid), array);
                    num3 = ((num4 < 0.0) ? (-1.0) : 1.0);
                    Debug.WriteLine("[MAKE HOLE] Line Edge side reference=" + ((sidePoint != null) ? "selected point" : "face center") + ", sign=" + num3.ToString("0", CultureInfo.InvariantCulture));
                }
                double num5 = 0.0;
                try
                {
                    num5 = item.GetArea();
                }
                catch
                {
                }
                double[] array2 = ((num3 != 0.0) ? new double[2]
                {
                num3,
                0.0 - num3
                } : new double[2] { 1.0, -1.0 });
                for (int i = 0; i < array2.Length; i++)
                {
                    double num6 = array2[i];
                    double offsetFaceGap = GetOffsetFaceGap(item, edgeGeometry, array, distance * num6);
                    double num7 = ((num3 != 0.0 && num6 != num3) ? (distance * 2.0) : 0.0);
                    double num8 = offsetFaceGap + num7 - Math.Min(num5, 1.0) * 1E-06;
                    Debug.WriteLine("[MAKE HOLE] Line Edge offset candidate. sign=" + num6.ToString("0", CultureInfo.InvariantCulture) + ", faceGap=" + (offsetFaceGap * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm, faceArea=" + (num5 * 1000000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm2");
                    if (num8 < num)
                    {
                        num = num8;
                        num2 = num5;
                        face = item;
                        signedDistance = distance * num6;
                    }
                }
            }
            bool result = face != null;
            Debug.WriteLine("[MAKE HOLE] Line Edge resolved offset. resolved=" + result + ", distance=" + (signedDistance * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm, score=" + (num * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm, faceArea=" + (num2 * 1000000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm2");
            return result;
        }

        private double GetOffsetFaceGap(Face2 face, EdgeGeometry edge, double[] offsetDirection, double signedDistance)
        {
            if (face == null || edge == null || offsetDirection == null)
            {
                return double.MaxValue;
            }
            double[][] array = new double[3][] { edge.Start, edge.Mid, edge.End };
            double num = 0.0;
            double num2 = 0.0;
            int num3 = 0;
            double[][] array2 = array;
            foreach (double[] array3 in array2)
            {
                if (IsPoint(array3))
                {
                    double distanceToFace = GetDistanceToFace(face, Add(array3, Scale(offsetDirection, signedDistance)));
                    if (distanceToFace == double.MaxValue)
                    {
                        return double.MaxValue;
                    }
                    num = Math.Max(num, distanceToFace);
                    num2 += distanceToFace;
                    num3++;
                }
            }
            if (num3 == 0)
            {
                return double.MaxValue;
            }
            return num + num2 / (double)num3;
        }

        private double GetStraightOffsetDistance(Face2 face, EdgeGeometry edge, double distance)
        {
            if (face == null || edge == null || !TryGetFaceNormalAtPoint(face, edge.Mid, out var normal))
            {
                return distance;
            }
            double[] array = Normalize(Cross(normal, edge.Direction));
            if (array == null)
            {
                return distance;
            }
            double distanceToFace = GetDistanceToFace(face, Add(edge.Mid, Scale(array, distance)));
            double distanceToFace2 = GetDistanceToFace(face, Add(edge.Mid, Scale(array, 0.0 - distance)));
            double num = ((distanceToFace <= distanceToFace2) ? distance : (0.0 - distance));
            Debug.WriteLine("[MAKE HOLE] Line Edge offset side. positiveGap=" + (distanceToFace * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm, negativeGap=" + (distanceToFace2 * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm, distance=" + (num * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm");
            return num;
        }

        private double GetDistanceToFace(Face2 face, double[] point)
        {
            if (face == null || !IsPoint(point))
            {
                return double.MaxValue;
            }
            try
            {
                if (face.GetClosestPointOn(point[0], point[1], point[2]) is double[] array && array.Length >= 3)
                {
                    return Distance(point, new double[3]
                    {
                    array[0],
                    array[1],
                    array[2]
                    });
                }
            }
            catch
            {
            }
            return double.MaxValue;
        }

        private bool TryCreateStraightEdgeOffsetAttempt(ModelDoc2 model, Face2 face, Edge edge, EdgeGeometry edgeGeometry, Feature seedFeature, MakeHoleOptions options, double signedDistance, bool requireStraightLine, out int pointCount, out string message)
        {
            pointCount = 0;
            message = "";
            model.ClearSelection2(All: true);
            if (!SelectFace(face, append: false))
            {
                message = "Khong chon duoc mat phang cua line edge.";
                return false;
            }
            model.SketchManager.InsertSketch(UpdateEditRebuild: true);
            Sketch activeSketch = GetActiveSketch(model);
            if (activeSketch == null)
            {
                message = "Khong tao duoc sketch cho Offset Edge.";
                return false;
            }
            double num = signedDistance;
            if (TryCreateNativeStraightEdgeOffsetInActiveSketch(model, activeSketch, face, edge, edgeGeometry, num, signedDistance, requireStraightLine, out var offsetSegment))
            {
                Debug.WriteLine("[MAKE HOLE] " + (requireStraightLine ? "Line Flow" : "Spline Flow") + " uses native offset edge.");
                if (requireStraightLine)
                {
                    TryCreateLineEdgeOffsetDimension(model, edge, offsetSegment, edgeGeometry, face, num);
                }
            }
            else if (TryCreateNativeStraightEdgeOffsetInActiveSketch(model, activeSketch, face, edge, edgeGeometry, 0.0 - num, signedDistance, requireStraightLine, out offsetSegment))
            {
                num = 0.0 - num;
                Debug.WriteLine("[MAKE HOLE] " + (requireStraightLine ? "Line Flow" : "Spline Flow") + " uses native offset edge reversed.");
                if (requireStraightLine)
                {
                    TryCreateLineEdgeOffsetDimension(model, edge, offsetSegment, edgeGeometry, face, num);
                }
            }
            else
            {
                if (!requireStraightLine)
                {
                    DeleteSketchSegments(model, GetSketchSegments(activeSketch));
                    model.SketchManager.InsertSketch(UpdateEditRebuild: true);
                    message = "Khong tao duoc Spline Flow bang Sketch Offset. Hay kiem tra spline/Dim Edge X.";
                    return false;
                }
                DeleteSketchSegments(model, GetSketchSegments(activeSketch));
                if (TryCreateStraightOffsetLineInActiveSketch(model, activeSketch, face, edgeGeometry, num, out offsetSegment) && IsUsableManualOffsetSegment(activeSketch, offsetSegment, edgeGeometry, signedDistance, face))
                {
                    Debug.WriteLine("[MAKE HOLE] Line Edge uses manual planar offset line.");
                    TryCreateLineEdgeOffsetDimension(model, edge, offsetSegment, edgeGeometry, face, num);
                }
                else
                {
                    DeleteSketchSegments(model, GetSketchSegments(activeSketch));
                    if (!TryCreateStraightOffsetLineInActiveSketch(model, activeSketch, face, edgeGeometry, 0.0 - num, out offsetSegment) || !IsUsableManualOffsetSegment(activeSketch, offsetSegment, edgeGeometry, signedDistance, face))
                    {
                        DeleteSketchSegments(model, GetSketchSegments(activeSketch));
                        model.SketchManager.InsertSketch(UpdateEditRebuild: true);
                        message = "Khong tao duoc Offset Edge dung khoang cach. Hay kiem tra line edge va Dim Edge X.";
                        return false;
                    }
                    num = 0.0 - num;
                    Debug.WriteLine("[MAKE HOLE] Line Edge uses manual planar offset line reversed.");
                    TryCreateLineEdgeOffsetDimension(model, edge, offsetSegment, edgeGeometry, face, num);
                }
            }
            List<SketchSegment> sketchSegments = GetSketchSegments(activeSketch);
            List<double[]> list = BuildPathPointsFromSketchSegments(sketchSegments);
            List<double[]> list2 = BuildSplitPoints(list, options);
            List<double[]> list3 = BuildDivisionPoints(list, options);
            Debug.WriteLine("[MAKE HOLE] Offset Edge ok. distance=" + (num * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm, desiredDistance=" + (signedDistance * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm, segments=" + sketchSegments.Count + ", pathPoints=" + list.Count + ", splitPoints=" + list2.Count + ", holePoints=" + list3.Count);
            if (list.Count < 2 || list2.Count == 0)
            {
                model.SketchManager.InsertSketch(UpdateEditRebuild: true);
                message = "Da offset edge nhung khong doc duoc duong de chia.";
                return false;
            }

            // Split truoc, sau do moi tao seed point.
            // Neu tao seed truoc khi split, SolidWorks co the thay the segment cu va
            // relation cua point voi duong dan se bi mat.
            pointCount = SplitSketchSegments(model, activeSketch, sketchSegments, list2);
            Debug.WriteLine("[MAKE HOLE] Offset Edge split result. splitCount=" + pointCount);
            Debug.WriteLine("[MAKE HOLE] Offset Edge split endpoint dims=" + TryCreateSplitEndpointDimensions(model, activeSketch, list, list2));

            List<SketchSegment> sketchSegments2 = GetSketchSegments(activeSketch);
            bool circleHole = string.Equals(options.HoleType, "Circle", StringComparison.OrdinalIgnoreCase);
            // Create the driven length dimension while activeSketch is still open;
            // TryCreateSeedPatternPointLockedToPath calls EditRebuild3(), which exits the 2D sketch.
            string precreatedLengthDim = circleHole ? TryCreateCurveLengthDimension(model, sketchSegments2) : null;

            // Seed point dung de dan Curve Pattern phai nam COINCIDENT voi duong dan.
            // Uu tien coincident voi endpoint vua split; neu khong tim thay endpoint
            // phu hop thi fallback coincident point-on-curve voi segment gan nhat.
            SketchPoint seedPatternPoint = TryCreateSeedPatternPointLockedToPath(
                model,
                list3,
                sketchSegments2);

            Debug.WriteLine("[MAKE HOLE] Line/Spline Flow seed point locked to path="
                + (seedPatternPoint != null));

            model.SketchManager.InsertSketch(UpdateEditRebuild: true);
            if (circleHole)
            {
                BeginHybridHoleWizard(model, face, activeSketch, sketchSegments2, list3.Count, options, precreatedPatternLengthDimensionName: precreatedLengthDim);
                return true;
            }
            if (string.Equals(options.HoleType, "Loose", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryGetFaceNormalAtPoint(face, edgeGeometry.Mid, out var faceNormal))
                {
                    message = "Line Flow khong lay duoc phap tuyen mat de tao lo dai.";
                    return false;
                }
                Feature looseCut = CreateCutHoles(model, face, edgeGeometry.Direction, faceNormal, ToHolePoints(list3), options);
                if (looseCut == null)
                {
                    message = "Line Flow da chia duong nhung khong tao duoc lo dai.";
                    return false;
                }
                Debug.WriteLine("[MAKE HOLE] Line Flow loose holes created. points=" + list3.Count + ", feature=" + SafeFeatureName(looseCut));
                return true;
            }
            return true;
        }

        private bool TryCreateNativeStraightEdgeOffsetInActiveSketch(ModelDoc2 model, Sketch activeSketch, Face2 face, Edge edge, EdgeGeometry edgeGeometry, double apiOffsetDistance, double desiredSignedDistance, bool requireStraightLine, out SketchSegment offsetSegment)
        {
            offsetSegment = null;
            if (model == null || activeSketch == null || edge == null || edgeGeometry == null)
            {
                return false;
            }
            try
            {
                DeleteSketchSegments(model, GetSketchSegments(activeSketch));
                model.ClearSelection2(All: true);
                if (!SelectEdge(edge, append: false))
                {
                    Debug.WriteLine("[MAKE HOLE] Native Line Edge offset skip. Cannot select source edge.");
                    return false;
                }
                bool offsetCreated = model.SketchOffsetEntities2(apiOffsetDistance, BothDirections: false, Chain: false);
                if (!offsetCreated)
                {
                    Debug.WriteLine("[MAKE HOLE] Native Line Edge offset API returned false. distance=" + (apiOffsetDistance * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm");
                    return false;
                }
                List<SketchSegment> sketchSegments = GetSketchSegments(activeSketch);
                offsetSegment = (requireStraightLine
                    ? FindBestOffsetSegment(
                        sketchSegments,
                        activeSketch,
                        edgeGeometry,
                        Math.Abs(desiredSignedDistance),
                        face)
                    : FindLongestSketchSegment(sketchSegments));

                // Spline Flow:
                // SketchOffsetEntities2 da la API native cua SolidWorks va apiOffsetDistance
                // da mang dau +/- duoc tinh tu sidePoint / face side. Validator cu dang doc
                // SketchSegment trong he toa do khac va bien offset 7 mm thanh ~76-88000 mm,
                // vi vay no xoa mot offset ma SolidWorks vua tao thanh cong.
                //
                // Voi Spline Flow, chi yeu cau API native tao duoc segment. Khong dung
                // validator toa do cu de quyet dinh xoa segment nua.
                if (!requireStraightLine)
                {
                    bool splineOk = offsetSegment != null && sketchSegments.Count > 0;

                    Debug.WriteLine("[MAKE HOLE] Native Spline Flow offset TRUST SOLIDWORKS."
                        + " ok=" + splineOk
                        + ", apiDistance="
                        + (apiOffsetDistance * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                        + "mm, requestedSide="
                        + (desiredSignedDistance * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                        + "mm, segments=" + sketchSegments.Count);

                    if (!splineOk)
                    {
                        DeleteSketchSegments(model, sketchSegments);
                    }

                    return splineOk;
                }

                // Line Flow van giu validator cu vi line co the do khoang cach on dinh.
                bool flag = offsetSegment != null
                    && IsOffsetSegmentOnDesiredSide(
                        activeSketch,
                        offsetSegment,
                        edgeGeometry,
                        face,
                        desiredSignedDistance,
                        "Line Flow native");

                Debug.WriteLine("[MAKE HOLE] Native Line Flow offset. ok=" + flag
                    + ", apiDistance="
                    + (apiOffsetDistance * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                    + "mm, desiredSide="
                    + (desiredSignedDistance * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                    + "mm, segments=" + sketchSegments.Count);

                if (!flag)
                {
                    DeleteSketchSegments(model, sketchSegments);
                }

                return flag;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Native Line Edge offset failed: " + ex.Message);
                try
                {
                    DeleteSketchSegments(model, GetSketchSegments(activeSketch));
                }
                catch
                {
                }
                return false;
            }
        }

        private bool IsOffsetSegmentOnDesiredSide(Sketch activeSketch, SketchSegment offsetSegment, EdgeGeometry edgeGeometry, Face2 face, double desiredSignedDistance, string label)
        {
            if (offsetSegment == null || edgeGeometry == null || face == null || Math.Abs(desiredSignedDistance) <= 1E-06)
            {
                return true;
            }

            // IMPORTANT:
            // ISketchSegment.GetCurve() / Curve.Evaluate() is already usable in the
            // same model coordinate system as the selected Edge curve.  The previous
            // validator read SketchPoint data and always applied SketchToModel again;
            // for a native SketchOffsetEntities2 result this can double-transform the
            // candidate and make a real 7 mm offset look like tens of millimeters.
            // Validate from the segment curve first, and use the old transformed-point
            // route only as a fallback when SolidWorks does not expose a curve.
            int sourceSampleCount = 128;
            if (edgeGeometry.Length > 0.0)
            {
                sourceSampleCount = Math.Max(128, Math.Min(800, (int)Math.Ceiling(edgeGeometry.Length / 0.005) + 1));
            }
            double expectedDistance = Math.Abs(desiredSignedDistance);
            List<double[]> sourcePoints = SampleCurve(edgeGeometry, sourceSampleCount);
            List<double[]> offsetPoints = GetOffsetValidationModelPoints(activeSketch, offsetSegment, edgeGeometry, expectedDistance);
            if (sourcePoints.Count < 2 || offsetPoints == null || offsetPoints.Count < 2)
            {
                Debug.WriteLine("[MAKE HOLE] Offset validation skipped. label=" + label + ", reason=not enough sample points");
                return true;
            }

            double distanceTolerance = Math.Max(0.001, expectedDistance * 0.25);
            List<double> signedDistances = new List<double>();
            int step = Math.Max(1, offsetPoints.Count / 24);

            for (int i = 0; i < offsetPoints.Count; i += step)
            {
                double[] offsetPoint = offsetPoints[i];
                if (!IsPoint(offsetPoint))
                {
                    continue;
                }

                int nearestPointIndex = GetNearestPointIndex(sourcePoints, offsetPoint);
                if (nearestPointIndex < 0 || nearestPointIndex >= sourcePoints.Count)
                {
                    continue;
                }

                double[] sourcePoint = sourcePoints[nearestPointIndex];
                double[] sampleTangent = GetSampleTangent(sourcePoints, nearestPointIndex);
                if (sampleTangent == null || !TryGetFaceNormalAtPoint(face, sourcePoint, out var normal))
                {
                    continue;
                }

                double[] sideVector = Normalize(Cross(normal, sampleTangent));
                if (sideVector == null)
                {
                    continue;
                }

                double signedDistance = Dot(Subtract(offsetPoint, sourcePoint), sideVector);
                if (!double.IsNaN(signedDistance) && !double.IsInfinity(signedDistance))
                {
                    signedDistances.Add(signedDistance);
                }
            }

            if (signedDistances.Count == 0)
            {
                Debug.WriteLine("[MAKE HOLE] Offset validation skipped. label=" + label + ", reason=no signed samples");
                return true;
            }

            // Prefer samples whose magnitude is closest to the requested offset.
            // This rejects endpoint/outlier samples instead of averaging the largest
            // values (the old code did exactly that and amplified bad samples).
            List<double> ranked = signedDistances
                .OrderBy(value => Math.Abs(Math.Abs(value) - expectedDistance))
                .ToList();
            int useCount = Math.Max(1, (int)Math.Ceiling(ranked.Count * 0.6));
            List<double> bestSamples = ranked.Take(useCount).OrderBy(value => value).ToList();
            double representativeSignedDistance;
            int middle = bestSamples.Count / 2;
            if (bestSamples.Count % 2 == 0 && bestSamples.Count >= 2)
            {
                representativeSignedDistance = (bestSamples[middle - 1] + bestSamples[middle]) * 0.5;
            }
            else
            {
                representativeSignedDistance = bestSamples[middle];
            }

            int sameSideCount = 0;
            foreach (double sample in bestSamples)
            {
                if (sample * desiredSignedDistance > 0.0)
                {
                    sameSideCount++;
                }
            }
            double sameSideRatio = (double)sameSideCount / bestSamples.Count;
            double actualDistance = Math.Abs(representativeSignedDistance);
            bool magnitudeOk = Math.Abs(actualDistance - expectedDistance) <= distanceTolerance;
            bool sideOk = representativeSignedDistance * desiredSignedDistance > 0.0 && sameSideRatio >= 0.60;
            bool ok = magnitudeOk && sideOk;

            Debug.WriteLine("[MAKE HOLE] Offset validation. label=" + label
                + ", ok=" + ok
                + ", desired=" + (desiredSignedDistance * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm"
                + ", actual=" + (representativeSignedDistance * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm"
                + ", tolerance=" + (distanceTolerance * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm"
                + ", magnitudeOk=" + magnitudeOk
                + ", sideOk=" + sideOk
                + ", sameSideRatio=" + sameSideRatio.ToString("0.###", CultureInfo.InvariantCulture)
                + ", sourceSamples=" + sourcePoints.Count
                + ", offsetSamples=" + offsetPoints.Count
                + ", used=" + bestSamples.Count);

            return ok;
        }

        private double[] SketchPointToModelPoint(Sketch sketch, double[] point, bool log = true)
        {
            if (sketch == null || !IsPoint(point) || swApp == null)
            {
                return point;
            }
            try
            {
                MathUtility mathUtility = swApp.GetMathUtility() as MathUtility;
                MathTransform modelToSketchTransform = sketch.ModelToSketchTransform as MathTransform;
                if (mathUtility == null || modelToSketchTransform == null)
                {
                    Debug.WriteLine("[MAKE HOLE] Sketch point transform skipped: missing MathUtility or ModelToSketchTransform");
                    return point;
                }
                MathTransform sketchToModelTransform = modelToSketchTransform.Inverse() as MathTransform;
                if (sketchToModelTransform == null)
                {
                    Debug.WriteLine("[MAKE HOLE] Sketch point transform skipped: inverse transform missing");
                    return point;
                }
                MathPoint mathPoint = mathUtility.CreatePoint(point) as MathPoint;
                MathPoint transformedPoint = mathPoint?.MultiplyTransform(sketchToModelTransform) as MathPoint;
                double[] array = transformedPoint?.ArrayData as double[];
                if (IsPoint(array))
                {
                    if (log)
                    {
                        Debug.WriteLine("[MAKE HOLE] Sketch point transformed to model. before=(" + (point[0] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "," + (point[1] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "," + (point[2] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "), after=(" + (array[0] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "," + (array[1] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "," + (array[2] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + ")");
                    }
                    return array;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Sketch point transform skipped: " + ex.Message);
            }
            return point;
        }

        private double[] ModelPointToSketchPoint(Sketch sketch, double[] point, bool log = true)
        {
            if (sketch == null || !IsPoint(point) || swApp == null)
            {
                return point;
            }
            try
            {
                MathUtility mathUtility = swApp.GetMathUtility() as MathUtility;
                MathTransform modelToSketchTransform = sketch.ModelToSketchTransform as MathTransform;
                if (mathUtility == null || modelToSketchTransform == null)
                {
                    Debug.WriteLine("[MAKE HOLE] Model point transform skipped: missing MathUtility or ModelToSketchTransform");
                    return point;
                }
                MathPoint mathPoint = mathUtility.CreatePoint(point) as MathPoint;
                MathPoint transformedPoint = mathPoint?.MultiplyTransform(modelToSketchTransform) as MathPoint;
                double[] array = transformedPoint?.ArrayData as double[];
                if (IsPoint(array))
                {
                    if (log)
                    {
                        Debug.WriteLine("[MAKE HOLE] Model point transformed to sketch. before=(" + (point[0] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "," + (point[1] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "," + (point[2] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "), after=(" + (array[0] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "," + (array[1] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "," + (array[2] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + ")");
                    }
                    return array;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Model point transform skipped: " + ex.Message);
            }
            return point;
        }

        private List<double[]> GetSketchSegmentModelPoints(Sketch sketch, SketchSegment segment)
        {
            List<double[]> sketchPoints = GetSketchSegmentPointsFallback(segment);
            if (sketchPoints == null || sketchPoints.Count < 2)
            {
                sketchPoints = BuildSegmentSamplePoints(segment);
            }
            List<double[]> modelPoints = new List<double[]>();
            if (sketchPoints == null)
            {
                return modelPoints;
            }
            foreach (double[] sketchPoint in sketchPoints)
            {
                double[] modelPoint = SketchPointToModelPoint(sketch, sketchPoint, log: false);
                if (IsPoint(modelPoint))
                {
                    modelPoints.Add(modelPoint);
                }
            }
            return modelPoints;
        }

        private List<double[]> GetOffsetValidationModelPoints(
            Sketch activeSketch,
            SketchSegment segment,
            EdgeGeometry sourceGeometry,
            double expectedDistance)
        {
            List<double[]> empty = new List<double[]>();
            if (segment == null || sourceGeometry == null)
            {
                return empty;
            }

            // 1) Neu SolidWorks cho phep doc Curve truc tiep thi dung luon.
            try
            {
                Curve curve = segment.GetCurve() as Curve;
                if (curve != null && TryGetCurveGeometry(curve, out var geometry))
                {
                    int sampleCount = 128;
                    if (geometry.Length > 0.0)
                    {
                        sampleCount = Math.Max(128, Math.Min(800, (int)Math.Ceiling(geometry.Length / 0.005) + 1));
                    }
                    List<double[]> directPoints = SampleCurve(geometry, sampleCount);
                    if (directPoints != null && directPoints.Count >= 2)
                    {
                        double directScore = GetOffsetCandidateDistanceScore(directPoints, sourceGeometry, expectedDistance, out var directMedian);
                        Debug.WriteLine("[MAKE HOLE] Offset validation direct Curve. samples=" + directPoints.Count
                            + ", medianDistance=" + ((directMedian == double.MaxValue) ? "n/a" : (directMedian * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm")
                            + ", expected=" + (expectedDistance * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm");

                        // Chi chap nhan direct Curve neu no cung he toa do voi model edge.
                        // Neu median cach qua xa thi Curve cua SketchSegment dang o sketch-space.
                        if (directScore != double.MaxValue
                            && directMedian <= Math.Max(expectedDistance * 8.0, 0.050))
                        {
                            return directPoints;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Offset validation direct curve failed: " + ex.Message);
            }

            // 2) Cach an toan cho native SketchOffsetEntities2:
            // Doc Start/End/Center trong SKETCH coordinate, transform TUNG DIEM sang
            // MODEL coordinate, sau do moi tai tao cung trong model-space.
            // Khong tai tao cung trong sketch-space bang GetNormalVector nua vi normal
            // do SolidWorks tra ve co the nam o model-space, tron 2 he toa do se tao
            // ra cung gia rat lon (log v2 da thay ~88 m).
            List<double[]> rebuiltModelPoints = TryBuildOffsetSegmentModelPoints(
                activeSketch,
                segment,
                96);
            if (rebuiltModelPoints != null && rebuiltModelPoints.Count >= 2)
            {
                double rebuiltScore = GetOffsetCandidateDistanceScore(
                    rebuiltModelPoints,
                    sourceGeometry,
                    expectedDistance,
                    out var rebuiltMedian);

                Debug.WriteLine("[MAKE HOLE] Offset validation rebuilt in MODEL space. samples="
                    + rebuiltModelPoints.Count
                    + ", medianDistance=" + ((rebuiltMedian == double.MaxValue) ? "n/a" : (rebuiltMedian * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm")
                    + ", expected=" + (expectedDistance * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm"
                    + ", score=" + ((rebuiltScore == double.MaxValue) ? "n/a" : (rebuiltScore * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm"));

                if (rebuiltScore != double.MaxValue)
                {
                    return rebuiltModelPoints;
                }
            }

            // 3) Fallback cu chi de debug/tuong thich voi segment la.
            // Neu ca RAW va transformed deu cach source hang chuc met thi KHONG dung
            // chung de quyet dinh side nua.
            List<double[]> rawPoints = GetSketchSegmentPointsFallback(segment);
            if (rawPoints == null || rawPoints.Count < 2)
            {
                rawPoints = BuildSegmentSamplePoints(segment);
            }

            List<double[]> transformedPoints = new List<double[]>();
            if (rawPoints != null)
            {
                foreach (double[] point in rawPoints)
                {
                    double[] modelPoint = SketchPointToModelPoint(activeSketch, point, log: false);
                    if (IsPoint(modelPoint))
                    {
                        transformedPoints.Add(modelPoint);
                    }
                }
            }

            double rawScore = GetOffsetCandidateDistanceScore(rawPoints, sourceGeometry, expectedDistance, out var rawMedian);
            double transformedScore = GetOffsetCandidateDistanceScore(transformedPoints, sourceGeometry, expectedDistance, out var transformedMedian);
            double maxReasonableDistance = Math.Max(expectedDistance * 8.0, 0.050);

            bool rawUsable = rawPoints != null && rawPoints.Count >= 2
                && rawScore < double.MaxValue && rawMedian <= maxReasonableDistance;
            bool transformedUsable = transformedPoints.Count >= 2
                && transformedScore < double.MaxValue && transformedMedian <= maxReasonableDistance;

            if (rawUsable && (!transformedUsable || rawScore <= transformedScore))
            {
                Debug.WriteLine("[MAKE HOLE] Offset validation fallback RAW accepted. medianDistance="
                    + (rawMedian * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm");
                return rawPoints;
            }

            if (transformedUsable)
            {
                Debug.WriteLine("[MAKE HOLE] Offset validation fallback SKETCH->MODEL accepted. medianDistance="
                    + (transformedMedian * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm");
                return transformedPoints;
            }

            Debug.WriteLine("[MAKE HOLE] Offset validation points rejected: all coordinate candidates are unreasonable."
                + " rawMedian=" + ((rawMedian == double.MaxValue) ? "n/a" : (rawMedian * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm")
                + ", transformedMedian=" + ((transformedMedian == double.MaxValue) ? "n/a" : (transformedMedian * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm")
                + ", maxReasonable=" + (maxReasonableDistance * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm");
            return empty;
        }

        private List<double[]> TryBuildOffsetSegmentModelPoints(
            Sketch activeSketch,
            SketchSegment segment,
            int sampleCount)
        {
            List<double[]> result = new List<double[]>();
            if (activeSketch == null || segment == null || sampleCount < 2)
            {
                return result;
            }

            int segmentType;
            try
            {
                segmentType = segment.GetType();
            }
            catch
            {
                return result;
            }

            // Arc: transform Start/End/Center first, then rebuild in MODEL space.
            if (segmentType == 1)
            {
                double[] startSketch = GetSketchPointCoordinates(TryCall(segment, "GetStartPoint2"));
                double[] endSketch = GetSketchPointCoordinates(TryCall(segment, "GetEndPoint2"));
                double[] centerSketch = GetSketchPointCoordinates(TryCall(segment, "GetCenterPoint2"));
                if (!IsPoint(startSketch) || !IsPoint(endSketch) || !IsPoint(centerSketch))
                {
                    return result;
                }

                double[] startModel = SketchPointToModelPoint(activeSketch, startSketch, log: false);
                double[] endModel = SketchPointToModelPoint(activeSketch, endSketch, log: false);
                double[] centerModel = SketchPointToModelPoint(activeSketch, centerSketch, log: false);
                double[] modelNormal = GetSketchModelNormal(activeSketch);
                if (!IsPoint(startModel) || !IsPoint(endModel) || !IsPoint(centerModel) || modelNormal == null)
                {
                    return result;
                }

                double[] startRadial = Normalize(Subtract(startModel, centerModel));
                double[] endRadial = Normalize(Subtract(endModel, centerModel));
                if (startRadial == null || endRadial == null)
                {
                    return result;
                }

                double[] tangentBasis = Normalize(Cross(modelNormal, startRadial));
                if (tangentBasis == null)
                {
                    return result;
                }

                double sweep = Math.Atan2(Dot(endRadial, tangentBasis), Dot(endRadial, startRadial));
                int rotationDir = 1;
                try
                {
                    rotationDir = Convert.ToInt32(TryCall(segment, "GetRotationDir"), CultureInfo.InvariantCulture);
                }
                catch
                {
                }

                if (rotationDir < 0 && sweep > 0.0)
                {
                    sweep -= Math.PI * 2.0;
                }
                else if (rotationDir >= 0 && sweep < 0.0)
                {
                    sweep += Math.PI * 2.0;
                }

                double radius = Distance(startModel, centerModel);
                if (radius <= 1E-09 || Math.Abs(sweep) <= 1E-09)
                {
                    return result;
                }

                for (int i = 0; i < sampleCount; i++)
                {
                    double t = (double)i / (double)(sampleCount - 1);
                    double angle = sweep * t;
                    double[] radial = Add(
                        Scale(startRadial, Math.Cos(angle)),
                        Scale(tangentBasis, Math.Sin(angle)));
                    result.Add(Add(centerModel, Scale(radial, radius)));
                }

                Debug.WriteLine("[MAKE HOLE] Rebuilt native arc after per-point Sketch->Model transform."
                    + " radius=" + (radius * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm"
                    + ", sweepDeg=" + (sweep * 180.0 / Math.PI).ToString("0.###", CultureInfo.InvariantCulture));
                return result;
            }

            // Line/spline fallback: lay cac point SketchSegment tra ve roi transform
            // tung point sang model. Khong transform lai mot curve da duoc tai tao bang
            // normal o he toa do khac.
            List<double[]> raw = new List<double[]>();
            AddSketchPointObject(raw, TryCall(segment, "GetStartPoint2"));
            AddSketchPointObject(raw, TryCall(segment, "GetEndPoint2"));
            if (raw.Count < 2)
            {
                AddSketchPointArray(raw, TryCall(segment, "GetPoints2"));
            }
            if (raw.Count < 2)
            {
                AddSketchPointArray(raw, TryCall(segment, "GetPoints"));
            }

            foreach (double[] point in raw)
            {
                double[] modelPoint = SketchPointToModelPoint(activeSketch, point, log: false);
                if (IsPoint(modelPoint))
                {
                    result.Add(modelPoint);
                }
            }
            return result;
        }

        private double[] GetSketchModelNormal(Sketch sketch)
        {
            if (sketch == null)
            {
                return null;
            }

            double[] origin = SketchPointToModelPoint(sketch, new double[3] { 0.0, 0.0, 0.0 }, log: false);
            double[] xPoint = SketchPointToModelPoint(sketch, new double[3] { 1.0, 0.0, 0.0 }, log: false);
            double[] yPoint = SketchPointToModelPoint(sketch, new double[3] { 0.0, 1.0, 0.0 }, log: false);
            if (!IsPoint(origin) || !IsPoint(xPoint) || !IsPoint(yPoint))
            {
                return null;
            }

            double[] xAxis = Subtract(xPoint, origin);
            double[] yAxis = Subtract(yPoint, origin);
            return Normalize(Cross(xAxis, yAxis));
        }

        private double GetOffsetCandidateDistanceScore(
            List<double[]> candidatePoints,
            EdgeGeometry sourceGeometry,
            double expectedDistance,
            out double medianDistance)
        {
            medianDistance = double.MaxValue;
            if (candidatePoints == null || candidatePoints.Count < 2 || sourceGeometry == null)
            {
                return double.MaxValue;
            }

            int sourceSampleCount = 128;
            if (sourceGeometry.Length > 0.0)
            {
                sourceSampleCount = Math.Max(128, Math.Min(800, (int)Math.Ceiling(sourceGeometry.Length / 0.005) + 1));
            }
            List<double[]> sourcePoints = SampleCurve(sourceGeometry, sourceSampleCount);
            if (sourcePoints == null || sourcePoints.Count < 2)
            {
                return double.MaxValue;
            }

            List<double> distances = new List<double>();
            int step = Math.Max(1, candidatePoints.Count / 24);
            for (int i = 0; i < candidatePoints.Count; i += step)
            {
                double[] candidate = candidatePoints[i];
                if (!IsPoint(candidate))
                {
                    continue;
                }

                int nearestIndex = GetNearestPointIndex(sourcePoints, candidate);
                if (nearestIndex < 0 || nearestIndex >= sourcePoints.Count)
                {
                    continue;
                }

                double distance = Distance(candidate, sourcePoints[nearestIndex]);
                if (!double.IsNaN(distance) && !double.IsInfinity(distance))
                {
                    distances.Add(distance);
                }
            }

            if (distances.Count == 0)
            {
                return double.MaxValue;
            }

            distances.Sort();
            int middle = distances.Count / 2;
            medianDistance = (distances.Count % 2 == 0 && distances.Count >= 2)
                ? (distances[middle - 1] + distances[middle]) * 0.5
                : distances[middle];

            return Math.Abs(medianDistance - Math.Abs(expectedDistance));
        }

        private SketchSegment FindBestOffsetSegment(List<SketchSegment> segments, Sketch activeSketch, EdgeGeometry source, double expectedDistance, Face2 face)
        {
            SketchSegment result = null;
            double num = double.MaxValue;
            if (segments == null || source == null || expectedDistance <= 1E-06)
            {
                return null;
            }
            foreach (SketchSegment segment in segments)
            {
                if (IsUsableOffsetSegment(activeSketch, segment, source, expectedDistance, face))
                {
                    double[] sketchSegmentMidPoint = GetSketchSegmentModelMidPoint(activeSketch, segment);
                    double num2 = DistancePointToLine(sketchSegmentMidPoint, source.Start, source.Direction);
                    double num3 = Math.Abs(num2 - expectedDistance);
                    if (num3 < num)
                    {
                        num = num3;
                        result = segment;
                    }
                }
            }
            return result;
        }

        private bool IsUsableOffsetSegment(Sketch activeSketch, SketchSegment segment, EdgeGeometry source, double expectedDistance, Face2 face)
        {
            double[] sketchSegmentMidPoint = GetSketchSegmentModelMidPoint(activeSketch, segment);
            if (!IsPoint(sketchSegmentMidPoint) || source == null || expectedDistance <= 1E-06)
            {
                return false;
            }
            double num = DistancePointToLine(sketchSegmentMidPoint, source.Start, source.Direction);
            double sketchSegmentApproxLength = GetSketchSegmentApproxLength(segment);
            double sketchSegmentFaceGap = GetSketchSegmentFaceGap(activeSketch, segment, face);
            double distanceTolerance = Math.Max(0.0005, expectedDistance * 0.05);
            bool result = Math.Abs(num - expectedDistance) <= distanceTolerance && sketchSegmentApproxLength >= source.Length * 0.45;
            Debug.WriteLine("[MAKE HOLE] Offset segment check. usable=" + result + ", distance=" + (num * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm, expected=" + (expectedDistance * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm, tolerance=" + (distanceTolerance * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm, length=" + (sketchSegmentApproxLength * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm, faceGapDiagnostic=" + (sketchSegmentFaceGap * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm");
            return result;
        }

        private bool IsUsableManualOffsetSegment(Sketch activeSketch, SketchSegment segment, EdgeGeometry source, double desiredSignedDistance, Face2 face)
        {
            double expectedDistance = Math.Abs(desiredSignedDistance);
            if (activeSketch == null || segment == null || source == null || expectedDistance <= 1E-06)
            {
                return false;
            }
            double sketchSegmentApproxLength = GetSketchSegmentApproxLength(segment);
            double[] modelMidPoint = GetSketchSegmentModelMidPoint(activeSketch, segment);
            double actualDistance = DistancePointToLine(modelMidPoint, source.Start, source.Direction);
            double distanceTolerance = Math.Max(0.0005, expectedDistance * 0.05);
            double sketchSegmentFaceGap = GetSketchSegmentFaceGap(activeSketch, segment, face);
            bool sideOk = IsOffsetSegmentOnDesiredSide(activeSketch, segment, source, face, desiredSignedDistance, "Line Flow manual");
            bool result = sideOk && Math.Abs(actualDistance - expectedDistance) <= distanceTolerance && sketchSegmentApproxLength >= source.Length * 0.45;
            Debug.WriteLine("[MAKE HOLE] Manual offset segment check. usable=" + result + ", sideOk=" + sideOk + ", actual=" + (actualDistance * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm, expected=" + (expectedDistance * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm, tolerance=" + (distanceTolerance * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm, length=" + (sketchSegmentApproxLength * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm, faceGapDiagnostic=" + ((sketchSegmentFaceGap == double.MaxValue) ? "n/a" : (sketchSegmentFaceGap * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)) + "mm");
            return result;
        }

        private double GetSketchSegmentFaceGap(Sketch activeSketch, SketchSegment segment, Face2 face)
        {
            if (segment == null || face == null)
            {
                return 0.0;
            }
            List<double[]> list = GetSketchSegmentModelPoints(activeSketch, segment);
            if (list == null || list.Count == 0)
            {
                return double.MaxValue;
            }
            double num = 0.0;
            double num2 = 0.0;
            int num3 = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (list.Count > 6 && i % Math.Max(1, list.Count / 6) != 0 && i != list.Count - 1)
                {
                    continue;
                }
                double[] point = list[i];
                if (IsPoint(point))
                {
                    double distanceToFace = GetDistanceToFace(face, point);
                    if (distanceToFace == double.MaxValue)
                    {
                        return double.MaxValue;
                    }
                    num = Math.Max(num, distanceToFace);
                    num2 += distanceToFace;
                    num3++;
                }
            }
            if (num3 == 0)
            {
                return double.MaxValue;
            }
            return num + num2 / (double)num3;
        }

        private double[] GetSketchSegmentMidPoint(SketchSegment segment)
        {
            List<double[]> list = GetSketchSegmentPointsFallback(segment);
            if (list == null || list.Count < 2)
            {
                list = BuildSegmentSamplePoints(segment);
            }
            if (list == null || list.Count == 0)
            {
                return null;
            }
            return list[list.Count / 2];
        }

        private double[] GetSketchSegmentModelMidPoint(Sketch activeSketch, SketchSegment segment)
        {
            List<double[]> modelPoints = GetSketchSegmentModelPoints(activeSketch, segment);
            if (modelPoints == null || modelPoints.Count == 0)
            {
                return null;
            }
            return modelPoints[modelPoints.Count / 2];
        }

        private double DistancePointToLine(double[] point, double[] linePoint, double[] lineDirection)
        {
            if (!IsPoint(point) || !IsPoint(linePoint) || !IsPoint(lineDirection))
            {
                return 0.0;
            }
            double[] left = Subtract(point, linePoint);
            double scale = Dot(left, lineDirection);
            double[] right = Add(linePoint, Scale(lineDirection, scale));
            return Distance(point, right);
        }

        private void DeleteSketchSegments(ModelDoc2 model, List<SketchSegment> segments)
        {
            if (model == null || segments == null || segments.Count == 0)
            {
                return;
            }
            try
            {
                model.ClearSelection2(All: true);
                bool flag = false;
                foreach (SketchSegment segment in segments)
                {
                    if (SelectSketchSegment(segment, flag))
                    {
                        flag = true;
                    }
                }
                if (flag)
                {
                    model.EditDelete();
                }
                model.ClearSelection2(All: true);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Delete sketch segments failed: " + ex.Message);
            }
        }

        private bool TryCreateStraightOffsetLineInActiveSketch(ModelDoc2 model, Sketch activeSketch, Face2 face, EdgeGeometry edgeGeometry, double signedDistance, out SketchSegment segment)
        {
            segment = null;
            if (model == null || activeSketch == null || face == null || edgeGeometry == null)
            {
                return false;
            }
            if (!TryGetFaceNormalAtPoint(face, edgeGeometry.Mid, out var normal))
            {
                return false;
            }
            double[] array = Normalize(Cross(normal, edgeGeometry.Direction));
            if (array == null)
            {
                return false;
            }
            double[] array2 = Add(edgeGeometry.Start, Scale(array, signedDistance));
            double[] array3 = Add(edgeGeometry.End, Scale(array, signedDistance));
            if (!IsPoint(array2) || !IsPoint(array3) || Distance(array2, array3) <= 1E-06)
            {
                return false;
            }
            double[] sketchStart = ModelPointToSketchPoint(activeSketch, array2, log: false);
            double[] sketchEnd = ModelPointToSketchPoint(activeSketch, array3, log: false);
            if (!IsPoint(sketchStart) || !IsPoint(sketchEnd) || Distance(sketchStart, sketchEnd) <= 1E-06)
            {
                return false;
            }
            try
            {
                object obj = model.SketchManager.CreateLine(sketchStart[0], sketchStart[1], sketchStart[2], sketchEnd[0], sketchEnd[1], sketchEnd[2]);
                segment = obj as SketchSegment;
                Debug.WriteLine("[MAKE HOLE] Line Edge manual offset line. ok=" + (segment != null) + ", distance=" + (signedDistance * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm, modelStart=(" + (array2[0] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "," + (array2[1] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "," + (array2[2] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "), sketchStart=(" + (sketchStart[0] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "," + (sketchStart[1] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "," + (sketchStart[2] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + ")");
                return segment != null;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Line Edge manual offset line failed: " + ex.Message);
                return false;
            }
        }

        private bool TryCreateLineEdgeOffsetDimension(ModelDoc2 model, Edge sourceEdge, SketchSegment offsetSegment, EdgeGeometry edgeGeometry, Face2 face, double signedDistance)
        {
            if (model == null || sourceEdge == null || offsetSegment == null || edgeGeometry == null)
            {
                return false;
            }
            if (!TryGetFaceNormalAtPoint(face, edgeGeometry.Mid, out var normal))
            {
                return false;
            }
            double[] array = Normalize(Cross(normal, edgeGeometry.Direction));
            if (array == null)
            {
                return false;
            }
            double num = ((signedDistance >= 0.0) ? 1.0 : (-1.0));
            double[] array2 = Add(edgeGeometry.Mid, Add(Scale(array, signedDistance + num * 0.003), Scale(edgeGeometry.Direction, 0.003)));
            try
            {
                bool previousValue;
                bool shouldRestore = TrySetInputDimensionOnCreate(model, enabled: false, out previousValue);
                object obj = null;
                try
                {
                    model.ClearSelection2(All: true);
                    if (!SelectEdge(sourceEdge, append: false) || !SelectSketchSegment(offsetSegment, append: true))
                    {
                        Debug.WriteLine("[MAKE HOLE] Line Edge X dim skip. Cannot select source edge and offset segment.");
                        model.ClearSelection2(All: true);
                        return false;
                    }
                    obj = model.AddDimension2(array2[0], array2[1], array2[2]);
                }
                finally
                {
                    RestoreInputDimensionOnCreate(model, shouldRestore, previousValue);
                }
                DisplayDimension displayDimension = obj as DisplayDimension;
                Dimension dimension = null;
                if (displayDimension != null)
                {
                    try
                    {
                        dimension = displayDimension.GetDimension2(0);
                    }
                    catch
                    {
                    }
                }
                if (dimension != null)
                {
                    TrySetDimensionSystemValue(dimension, Math.Abs(signedDistance), "Line Edge X");
                }
                Debug.WriteLine("[MAKE HOLE] Line Edge X dim created. ok=" + (obj != null) + ", value=" + (Math.Abs(signedDistance) * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm");
                model.ClearSelection2(All: true);
                return obj != null;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Line Edge X dim create failed: " + ex.Message);
                try
                {
                    model.ClearSelection2(All: true);
                }
                catch
                {
                }
                return false;
            }
        }

        private bool TrySetInputDimensionOnCreate(ModelDoc2 model, bool enabled, out bool previousValue)
        {
            previousValue = false;
            try
            {
                if (swApp != null)
                {
                    previousValue = swApp.GetUserPreferenceToggle(10);
                    swApp.SetUserPreferenceToggle(10, enabled);
                    Debug.WriteLine("[MAKE HOLE] Input dimension on create set at app to " + enabled);
                    return true;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Input dimension app preference set failed: " + ex.Message);
            }
            try
            {
                if (model == null)
                {
                    return false;
                }
                previousValue = model.GetUserPreferenceToggle(10);
                model.SetUserPreferenceToggle(10, enabled);
                Debug.WriteLine("[MAKE HOLE] Input dimension on create set at model to " + enabled);
                return true;
            }
            catch (Exception ex2)
            {
                Debug.WriteLine("[MAKE HOLE] Input dimension model preference set failed: " + ex2.Message);
                return false;
            }
        }

        private void RestoreInputDimensionOnCreate(ModelDoc2 model, bool shouldRestore, bool previousValue)
        {
            if (!shouldRestore)
            {
                return;
            }
            try
            {
                if (swApp != null)
                {
                    swApp.SetUserPreferenceToggle(10, previousValue);
                    Debug.WriteLine("[MAKE HOLE] Input dimension on create restored at app to " + previousValue);
                    return;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Input dimension app preference restore failed: " + ex.Message);
            }
            try
            {
                if (model != null)
                {
                    model.SetUserPreferenceToggle(10, previousValue);
                    Debug.WriteLine("[MAKE HOLE] Input dimension on create restored at model to " + previousValue);
                }
            }
            catch (Exception ex2)
            {
                Debug.WriteLine("[MAKE HOLE] Input dimension model preference restore failed: " + ex2.Message);
            }
        }

        private bool TrySetDimensionSystemValue(Dimension dimension, double valueMeters, string label)
        {
            if (dimension == null)
            {
                return false;
            }
            try
            {
                dimension.SystemValue = valueMeters;
                Debug.WriteLine("[MAKE HOLE] Dimension value set. label=" + label + ", value=" + (valueMeters * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm");
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Dimension value set failed. label=" + label + ", error=" + ex.Message);
                return false;
            }
        }

        private bool TryCreateOffsetOnSurfaceAttempt(ModelDoc2 model, Face2 face, Edge edge, Feature seedFeature, EdgeGeometry edgeGeometry, MakeHoleOptions options, double offsetDistance, bool reverse, bool chain, out int pointCount)
        {
            pointCount = 0;
            model.ClearSelection2(All: true);
            model.SketchManager.Insert3DSketch(UpdateEditRebuild: true);
            bool flag = SelectEdge(edge, append: false);
            if (!flag && face != null)
            {
                SelectFace(face, append: false);
                flag = SelectEdge(edge, append: true);
            }
            if (!flag)
            {
                model.SketchManager.Insert3DSketch(UpdateEditRebuild: true);
                return false;
            }
            bool flag2 = false;
            try
            {
                flag2 = model.Extension.SketchOffsetOnSurface(offsetDistance, reverse, chain, MakeConstruct: false);
            }
            catch
            {
                flag2 = false;
            }
            if (!flag2)
            {
                Debug.WriteLine("[MAKE HOLE] Offset failed. reverse=" + reverse + ", chain=" + chain + ", distance=" + offsetDistance.ToString("0.###", CultureInfo.InvariantCulture));
                model.SketchManager.Insert3DSketch(UpdateEditRebuild: true);
                return false;
            }
            Sketch sketch = GetActiveSketch(model) ?? GetNewestSketch(model);
            List<SketchSegment> list = GetSketchSegments(sketch);
            int count = list.Count;
            if (list.Count == 0)
            {
                list = GetSelectedSketchSegments(model);
            }
            List<double[]> list2 = BuildPathPointsFromSketchSegments(list);
            List<double[]> list3 = BuildSplitPoints(list2, options);
            List<double[]> list4 = BuildDivisionPoints(list2, options);
            Debug.WriteLine("[MAKE HOLE] Offset ok. reverse=" + reverse + ", chain=" + chain + ", sketch=" + ((sketch == null) ? "null" : "ok") + ", sketchSegments=" + count + ", selectedSegments=" + (list.Count - count) + ", segments=" + list.Count + ", pathPoints=" + list2.Count + ", splitPoints=" + list3.Count + ", holePoints=" + list4.Count);
            if (list2.Count < 2 || list3.Count == 0)
            {
                model.SketchManager.Insert3DSketch(UpdateEditRebuild: true);
                pointCount = 0;
                return true;
            }
            if (IsInContext3DSketch(model, sketch))
            {
                pointCount = 0;
                Debug.WriteLine("[MAKE HOLE] In-context 3D sketch: skip all split APIs.");
            }
            else
            {
                pointCount = SplitSketchSegments(model, sketch, list, list3);
                Debug.WriteLine("[MAKE HOLE] Split result. splitCount=" + pointCount);
                Debug.WriteLine("[MAKE HOLE] Split endpoint dims=" + TryCreateSplitEndpointDimensions(model, sketch, list2, list3));
            }
            List<SketchSegment> sketchSegments = GetSketchSegments(sketch);
            bool circleHole = string.Equals(options.HoleType, "Circle", StringComparison.OrdinalIgnoreCase);
            string precreatedLengthDim = circleHole ? TryCreateCurveLengthDimension(model, sketchSegments) : null;
            model.SketchManager.Insert3DSketch(UpdateEditRebuild: true);
            if (circleHole)
            {
                SketchPoint seedPoint = CreateStandaloneSeedPatternPoint(model, list4);
                Debug.WriteLine("[MAKE HOLE] Curve Flow standalone seed point=" + (seedPoint != null));
            }
            if (circleHole)
            {
                BeginHybridHoleWizard(model, face, sketch, sketchSegments, list4.Count, options, precreatedPatternLengthDimensionName: precreatedLengthDim);
            }
            return true;
        }

        private bool SelectEdge(Edge edge, bool append)
        {
            if (edge is Entity entity)
            {
                return entity.Select4(append, null);
            }
            return false;
        }

        private bool SelectEdgeWithMark(Edge edge, bool append, int mark)
        {
            if (edge == null)
            {
                return false;
            }
            SelectData selectData = null;
            try
            {
                selectData = ((((swApp?.ActiveDoc is ModelDoc2 modelDoc) ? modelDoc.SelectionManager : null) is SelectionMgr selectionMgr) ? selectionMgr.CreateSelectData() : null);
                if (selectData != null)
                {
                    selectData.Mark = mark;
                }
            }
            catch
            {
                selectData = null;
            }
            if (edge is Entity entity)
            {
                try
                {
                    return entity.Select4(append, selectData);
                }
                catch
                {
                    return false;
                }
            }
            return false;
        }

        private Sketch GetActiveSketch(ModelDoc2 model)
        {
            if (model == null)
            {
                return null;
            }
            try
            {
                if (model.GetActiveSketch2() is Sketch result)
                {
                    return result;
                }
            }
            catch
            {
            }
            try
            {
                return model.SketchManager?.ActiveSketch as Sketch;
            }
            catch
            {
                return null;
            }
        }

        private Sketch GetNewestSketch(ModelDoc2 model)
        {
            model = GetMakeHoleOwnerModel(model);
            if (model == null)
            {
                return null;
            }
            Sketch result = null;
            try
            {
                for (Feature feature = model.FirstFeature() as Feature; feature != null; feature = feature.GetNextFeature() as Feature)
                {
                    string text = "";
                    try
                    {
                        text = feature.GetTypeName2() ?? "";
                    }
                    catch
                    {
                    }
                    if ((text.IndexOf("ProfileFeature", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("3D", StringComparison.OrdinalIgnoreCase) >= 0) && feature.GetSpecificFeature2() is Sketch sketch)
                    {
                        result = sketch;
                    }
                }
            }
            catch
            {
            }
            return result;
        }

        private Feature GetNewestSketchFeatureWithSegments(ModelDoc2 model)
        {
            model = GetMakeHoleOwnerModel(model);
            if (model == null)
            {
                return null;
            }
            Feature feature = null;
            try
            {
                for (Feature feature2 = model.FirstFeature() as Feature; feature2 != null; feature2 = feature2.GetNextFeature() as Feature)
                {
                    if (feature2.GetSpecificFeature2() is Sketch sketch && GetSketchSegments(sketch).Count > 0)
                    {
                        feature = feature2;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] GetNewestSketchFeatureWithSegments failed: " + ex.Message);
            }
            Debug.WriteLine("[MAKE HOLE] Newest sketch feature with segments=" + ((feature == null) ? "null" : SafeFeatureName(feature)));
            return feature;
        }

        private Sketch GetNewestSketchWithSegments(ModelDoc2 model)
        {
            Feature newestSketchFeatureWithSegments = GetNewestSketchFeatureWithSegments(model);
            if (newestSketchFeatureWithSegments == null)
            {
                return null;
            }
            try
            {
                return newestSketchFeatureWithSegments.GetSpecificFeature2() as Sketch;
            }
            catch
            {
                return null;
            }
        }

        private List<SketchSegment> GetSelectedSketchSegments(ModelDoc2 model)
        {
            List<SketchSegment> list = new List<SketchSegment>();
            SelectionMgr selectionMgr = model?.SelectionManager as SelectionMgr;
            int num = selectionMgr?.GetSelectedObjectCount2(-1) ?? 0;
            for (int i = 1; i <= num; i++)
            {
                object selected = null;
                try
                {
                    selected = selectionMgr.GetSelectedObject6(i, -1);
                }
                catch
                {
                }
                AddSketchSegmentFromObject(list, selected);
            }
            return list;
        }

        private void AddSketchSegmentFromObject(List<SketchSegment> segments, object selected)
        {
            if (segments == null || selected == null)
            {
                return;
            }
            if (selected is SketchSegment item)
            {
                segments.Add(item);
            }
            else if (selected is Feature feature)
            {
                if (feature.GetSpecificFeature2() is Sketch sketch)
                {
                    segments.AddRange(GetSketchSegments(sketch));
                }
            }
            else if (selected is Sketch sketch2)
            {
                segments.AddRange(GetSketchSegments(sketch2));
            }
        }

        private List<SketchSegment> GetSketchSegments(Sketch sketch)
        {
            List<SketchSegment> list = new List<SketchSegment>();
            if (sketch == null)
            {
                return list;
            }
            try
            {
                object sketchSegments = sketch.GetSketchSegments();
                if (!(sketchSegments is Array array))
                {
                    return list;
                }
                foreach (object item2 in array)
                {
                    if (item2 is SketchSegment item)
                    {
                        list.Add(item);
                    }
                }
            }
            catch
            {
            }
            return list;
        }

        private List<SketchPoint> GetSketchPoints(Sketch sketch)
        {
            List<SketchPoint> list = new List<SketchPoint>();
            if (sketch == null)
            {
                return list;
            }
            object obj = null;
            try
            {
                obj = sketch.GetSketchPoints2();
            }
            catch
            {
                try
                {
                    obj = sketch.GetSketchPoints();
                }
                catch
                {
                    obj = null;
                }
            }
            if (!(obj is Array array))
            {
                return list;
            }
            foreach (object item2 in array)
            {
                if (item2 is SketchPoint item)
                {
                    list.Add(item);
                }
            }
            return list;
        }

        private SketchPoint FindNearestExistingSketchPoint(Sketch sketch, double[] target)
        {
            if (sketch == null || !IsPoint(target))
            {
                Debug.WriteLine("[MAKE HOLE] Existing point search skipped. sketch=" + ((sketch == null) ? "null" : "ok") + ", target=" + (IsPoint(target) ? "ok" : "null"));
                return null;
            }
            List<SketchPoint> sketchPoints = GetSketchPoints(sketch);
            SketchPoint sketchPoint = null;
            double num = double.MaxValue;
            foreach (SketchPoint item in sketchPoints)
            {
                double[] left = new double[3] { item.X, item.Y, item.Z };
                double num2 = Distance(left, target);
                if (num2 < num)
                {
                    num = num2;
                    sketchPoint = item;
                }
            }
            Debug.WriteLine("[MAKE HOLE] Existing sketch point search. points=" + sketchPoints.Count + ", found=" + ((sketchPoint == null) ? "False" : "True") + ", distance=" + ((num == double.MaxValue) ? "n/a" : ((num * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm")));
            return sketchPoint;
        }

        private List<double[]> BuildPathPointsFromSketchSegments(List<SketchSegment> segments)
        {
            List<double[]> list = new List<double[]>();
            if (segments == null || segments.Count == 0)
            {
                return list;
            }
            foreach (SketchSegment segment in segments)
            {
                int num = -1;
                try
                {
                    num = segment.GetType();
                }
                catch
                {
                }
                if (num == 0)
                {
                    AppendPathPoints(list, GetSketchSegmentPointsFallback(segment));
                    continue;
                }
                Curve curve = null;
                try
                {
                    curve = segment.GetCurve() as Curve;
                }
                catch
                {
                }
                if (curve == null)
                {
                    AppendPathPoints(list, GetSketchSegmentPointsFallback(segment));
                    continue;
                }
                if (!TryGetCurveGeometry(curve, out var geometry))
                {
                    AppendPathPoints(list, GetSketchSegmentPointsFallback(segment));
                    continue;
                }
                List<double[]> add = SampleCurve(geometry, 64);
                AppendPathPoints(list, add);
            }
            return list;
        }

        private List<double[]> GetSketchSegmentPointsFallback(SketchSegment segment)
        {
            List<double[]> list = new List<double[]>();
            if (segment == null)
            {
                return list;
            }
            try
            {
                Debug.WriteLine("[MAKE HOLE] Segment fallback. type=" + segment.GetType());
            }
            catch
            {
            }
            List<double[]> list2 = TryBuildArcPoints(segment, 64);
            if (list2.Count >= 2)
            {
                return list2;
            }
            AddSketchPointObject(list, TryCall(segment, "GetStartPoint2"));
            AddSketchPointObject(list, TryCall(segment, "GetEndPoint2"));
            if (list.Count >= 2)
            {
                return list;
            }
            AddSketchPointArray(list, TryCall(segment, "GetPoints2"));
            if (list.Count >= 2)
            {
                return list;
            }
            AddSketchPointArray(list, TryCall(segment, "GetPoints"));
            return list;
        }

        private List<double[]> TryBuildArcPoints(SketchSegment segment, int sampleCount)
        {
            List<double[]> list = new List<double[]>();
            if (segment == null || sampleCount < 2)
            {
                return list;
            }
            try
            {
                int type = segment.GetType();
                if (type != 1)
                {
                    return list;
                }
            }
            catch
            {
                return list;
            }
            double[] sketchPointCoordinates = GetSketchPointCoordinates(TryCall(segment, "GetStartPoint2"));
            double[] sketchPointCoordinates2 = GetSketchPointCoordinates(TryCall(segment, "GetEndPoint2"));
            double[] sketchPointCoordinates3 = GetSketchPointCoordinates(TryCall(segment, "GetCenterPoint2"));
            double[] array = Normalize(TryCall(segment, "GetNormalVector") as double[]);
            if (!IsPoint(sketchPointCoordinates) || !IsPoint(sketchPointCoordinates2) || !IsPoint(sketchPointCoordinates3) || array == null)
            {
                return list;
            }
            double[] array2 = Normalize(Subtract(sketchPointCoordinates, sketchPointCoordinates3));
            double[] array3 = Normalize(Subtract(sketchPointCoordinates2, sketchPointCoordinates3));
            if (array2 == null || array3 == null)
            {
                return list;
            }
            double[] array4 = Normalize(Cross(array, array2));
            if (array4 == null)
            {
                return list;
            }
            double num = Math.Atan2(Dot(array3, array4), Dot(array3, array2));
            int num2 = 1;
            try
            {
                num2 = Convert.ToInt32(TryCall(segment, "GetRotationDir"), CultureInfo.InvariantCulture);
            }
            catch
            {
            }
            if (num2 < 0 && num > 0.0)
            {
                num -= Math.PI * 2.0;
            }
            else if (num2 >= 0 && num < 0.0)
            {
                num += Math.PI * 2.0;
            }
            double num3 = Distance(sketchPointCoordinates, sketchPointCoordinates3);
            if (num3 <= 1E-06 || Math.Abs(num) <= 1E-06)
            {
                return list;
            }
            for (int i = 0; i < sampleCount; i++)
            {
                double num4 = (double)i / (double)(sampleCount - 1);
                double num5 = num * num4;
                double[] vector = Add(Scale(array2, Math.Cos(num5)), Scale(array4, Math.Sin(num5)));
                list.Add(Add(sketchPointCoordinates3, Scale(vector, num3)));
            }
            return list;
        }

        private double[] GetSketchPointCoordinates(object rawPoint)
        {
            if (rawPoint is SketchPoint sketchPoint)
            {
                return new double[3] { sketchPoint.X, sketchPoint.Y, sketchPoint.Z };
            }
            double[] array = rawPoint as double[];
            if (IsPoint(array))
            {
                return new double[3]
                {
                array[0],
                array[1],
                array[2]
                };
            }
            if (rawPoint is Vertex v)
            {
                try
                {
                    if (v.GetPoint() is double[] coords && coords.Length >= 3)
                    {
                        return new double[3] { coords[0], coords[1], coords[2] };
                    }
                }
                catch { }
            }
            if (rawPoint is RefPoint rp)
            {
                try
                {
                    if (rp.GetRefPoint() is MathPoint mp && mp.ArrayData is double[] coords && coords.Length >= 3)
                    {
                        return new double[3] { coords[0], coords[1], coords[2] };
                    }
                }
                catch { }
            }
            return null;
        }

        private object TryCall(object target, string methodName)
        {
            if (target == null || string.IsNullOrEmpty(methodName))
            {
                return null;
            }
            if (target is SketchArc arc)
            {
                switch (methodName)
                {
                    case "GetStartPoint2": return arc.GetStartPoint2();
                    case "GetEndPoint2": return arc.GetEndPoint2();
                    case "GetCenterPoint2": return arc.GetCenterPoint2();
                    case "GetNormalVector": return arc.GetNormalVector();
                    case "GetRotationDir": return arc.GetRotationDir();
                }
            }
            else if (target is SketchLine line)
            {
                switch (methodName)
                {
                    case "GetStartPoint2": return line.GetStartPoint2();
                    case "GetEndPoint2": return line.GetEndPoint2();
                }
            }
            else if (target is SketchSpline spline)
            {
                switch (methodName)
                {
                    case "GetPoints2": return spline.GetPoints2();
                    case "GetPoints": return spline.GetPoints();
                }
            }
            else if (target is SketchEllipse ellipse)
            {
                switch (methodName)
                {
                    case "GetCenterPoint2": return ellipse.GetCenterPoint2();
                    case "GetStartPoint2": return ellipse.GetStartPoint2();
                    case "GetEndPoint2": return ellipse.GetEndPoint2();
                }
            }
            return null;
        }

        private void AddSketchPointArray(List<double[]> points, object rawPoints)
        {
            if (!(rawPoints is Array array))
            {
                return;
            }
            foreach (object item in array)
            {
                AddSketchPointObject(points, item);
            }
        }

        private void AddSketchPointObject(List<double[]> points, object rawPoint)
        {
            if (points == null || rawPoint == null)
            {
                return;
            }
            if (rawPoint is SketchPoint sketchPoint)
            {
                points.Add(new double[3] { sketchPoint.X, sketchPoint.Y, sketchPoint.Z });
                return;
            }
            double[] array = rawPoint as double[];
            if (IsPoint(array))
            {
                points.Add(new double[3]
                {
                array[0],
                array[1],
                array[2]
                });
                return;
            }
            if (rawPoint is SketchPoint sp)
            {
                points.Add(new double[3] { sp.X, sp.Y, sp.Z });
                return;
            }
            if (rawPoint is Vertex v)
            {
                try
                {
                    if (v.GetPoint() is double[] coords && coords.Length >= 3)
                    {
                        points.Add(new double[3] { coords[0], coords[1], coords[2] });
                        return;
                    }
                }
                catch { }
            }
            if (rawPoint is RefPoint rp)
            {
                try
                {
                    if (rp.GetRefPoint() is MathPoint mp && mp.ArrayData is double[] coords && coords.Length >= 3)
                    {
                        points.Add(new double[3] { coords[0], coords[1], coords[2] });
                        return;
                    }
                }
                catch { }
            }
        }

        private bool TryGetCurveGeometry(Curve curve, out EdgeGeometry geometry)
        {
            geometry = null;
            if (curve == null)
            {
                return false;
            }
            if (!curve.GetEndParams(out var Start, out var End, out var _, out var _))
            {
                return false;
            }
            double[] array = curve.Evaluate(Start) as double[];
            double[] array2 = curve.Evaluate(End) as double[];
            if (!IsPoint(array) || !IsPoint(array2))
            {
                return false;
            }
            double[] array3 = Normalize(Subtract(array2, array));
            if (array3 == null)
            {
                return false;
            }
            geometry = new EdgeGeometry
            {
                Curve = curve,
                StartParam = Start,
                EndParam = End,
                Start = array,
                End = array2,
                Mid = GetCurvePointOrDefault(curve, (Start + End) * 0.5, Scale(Add(array, array2), 0.5)),
                Direction = array3,
                Length = Distance(array, array2)
            };
            return geometry.Length > 0.001;
        }

        private void AppendPathPoints(List<double[]> path, List<double[]> add)
        {
            if (path == null || add == null)
            {
                return;
            }
            foreach (double[] item in add)
            {
                if (IsPoint(item) && (path.Count == 0 || Distance(path[path.Count - 1], item) > 1E-06))
                {
                    path.Add(item);
                }
            }
        }

        private List<double[]> BuildDivisionPoints(List<double[]> pathPoints, MakeHoleOptions options)
        {
            List<double[]> list = new List<double[]>();
            if (pathPoints == null || pathPoints.Count < 2)
            {
                return list;
            }
            double num = options.LeftOffsetMm / 1000.0;
            double num2 = options.RightOffsetMm / 1000.0;
            double num3 = options.PitchMm / 1000.0;
            if (num < 0.0 || num2 < 0.0 || num3 <= 0.0)
            {
                return list;
            }
            List<double> list2 = BuildCumulativeLengths(pathPoints);
            double num4 = list2[list2.Count - 1];
            double num5 = (lastCalculatedPatternUsableLength = num4 - num - num2);
            if (num5 <= 0.001)
            {
                lastCalculatedPatternUsableLength = 0.0;
                return list;
            }
            int num6 = Math.Max(1, (int)Math.Round(num5 / num3, MidpointRounding.AwayFromZero));
            double num7 = num5 / (double)num6;
            int val = ((num7 <= num3) ? ((int)Math.Round(num5 / num3 + 1.0, MidpointRounding.AwayFromZero)) : ((int)Math.Round(num5 / num3 + 2.0, MidpointRounding.AwayFromZero)));
            val = Math.Max(2, val);
            double num8 = ((val > 1) ? (num5 / (double)(val - 1)) : 0.0);
            lastCalculatedPatternCount = val;
            lastCalculatedPatternSpacing = num8;
            Debug.WriteLine("[MAKE HOLE] Pattern formula. curveLength=" + (num4 * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm, usableLength=" + (num5 * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm, maxPitch=" + (num3 * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm, roundedGapCount=" + num6 + ", testPitch=" + (num7 * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm, holeCount=" + val + ", actualPitch=" + (num8 * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm");
            for (int i = 0; i < val; i++)
            {
                double distance = num + num8 * (double)i;
                double[] array = InterpolateByDistance(pathPoints, list2, distance);
                if (array != null)
                {
                    list.Add(array);
                }
            }
            return list;
        }

        private List<double[]> BuildSplitPoints(List<double[]> pathPoints, MakeHoleOptions options)
        {
            List<double[]> list = new List<double[]>();
            if (pathPoints == null || pathPoints.Count < 2)
            {
                return list;
            }
            double num = options.LeftOffsetMm / 1000.0;
            double num2 = options.RightOffsetMm / 1000.0;
            if (num <= 0.0 || num2 <= 0.0)
            {
                return list;
            }
            List<double> list2 = BuildCumulativeLengths(pathPoints);
            double num3 = list2[list2.Count - 1];
            double num4 = num3 - num2;
            if (num3 <= 0.001 || num >= num4)
            {
                return list;
            }
            double[] array = InterpolateByDistance(pathPoints, list2, num);
            double[] array2 = InterpolateByDistance(pathPoints, list2, num4);
            if (array != null)
            {
                list.Add(array);
            }
            if (array2 != null && Distance(array2, array) > 1E-06)
            {
                list.Add(array2);
            }
            return list;
        }

        private bool IsInContext3DSketch(ModelDoc2 model, Sketch sketch)
        {
            try
            {
                return model != null && model.GetType() == (int)swDocumentTypes_e.swDocASSEMBLY && sketch != null && sketch.Is3D();
            }
            catch
            {
                return false;
            }
        }

        private int SplitSketchSegments(ModelDoc2 model, Sketch sketch, List<SketchSegment> segments, List<double[]> splitPoints)
        {
            int num = 0;
            if (model == null || splitPoints == null || splitPoints.Count == 0)
            {
                return num;
            }
            if (IsInContext3DSketch(model, sketch))
            {
                Debug.WriteLine("[MAKE HOLE] In-context 3D sketch: SplitSketchSegments bypassed to avoid SolidWorks AccessViolation.");
                return 0;
            }
            for (int num2 = splitPoints.Count - 1; num2 >= 0; num2--)
            {
                double[] array = splitPoints[num2];
                if (IsPoint(array))
                {
                    List<SketchSegment> list = GetSketchSegments(sketch);
                    if (list.Count == 0)
                    {
                        list = GetSelectedSketchSegments(model);
                    }
                    if (list.Count == 0 && segments != null)
                    {
                        list.AddRange(segments);
                    }
                    SketchSegment sketchSegment = FindNearestSketchSegment(list, array);
                    if (sketchSegment == null)
                    {
                        Debug.WriteLine("[MAKE HOLE] Split skip. No segment near point.");
                    }
                    else
                    {
                        try
                        {
                            model.ClearSelection2(All: false);
                            if (!sketchSegment.Select4(Append: false, null))
                            {
                                goto IL_017b;
                            }
                            object obj = model.SketchManager.SplitOpenSegment(array[0], array[1], array[2]);
                            if (obj == null)
                            {
                                goto IL_017b;
                            }
                            num++;
                            Debug.WriteLine("[MAKE HOLE] SplitOpenSegment ok at " + array[0].ToString("0.###", CultureInfo.InvariantCulture) + ", " + array[1].ToString("0.###", CultureInfo.InvariantCulture) + ", " + array[2].ToString("0.###", CultureInfo.InvariantCulture));
                            goto end_IL_00bc;
                        IL_017b:
                            sketchSegment.SplitEntity(array[0], array[1], array[2], array[0], array[1], array[2]);
                            num++;
                        end_IL_00bc:;
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine("[MAKE HOLE] Split failed: " + ex.Message);
                        }
                    }
                }
            }
            return num;
        }

        private int TryCreateSplitEndpointDimensions(ModelDoc2 model, Sketch sketch, List<double[]> pathPoints, List<double[]> splitPoints)
        {
            if (model == null || sketch == null || pathPoints == null || pathPoints.Count < 2 || splitPoints == null || splitPoints.Count < 2)
            {
                return 0;
            }
            double[] array = pathPoints[0];
            double[] array2 = pathPoints[pathPoints.Count - 1];
            double[] array3 = splitPoints[0];
            double[] array4 = splitPoints[splitPoints.Count - 1];
            if (!IsPoint(array) || !IsPoint(array2) || !IsPoint(array3) || !IsPoint(array4))
            {
                return 0;
            }
            SketchPoint first = FindNearestExistingSketchPoint(sketch, array);
            SketchPoint second = FindNearestExistingSketchPoint(sketch, array3);
            SketchPoint first2 = FindNearestExistingSketchPoint(sketch, array4);
            SketchPoint second2 = FindNearestExistingSketchPoint(sketch, array2);
            double[] pointListCenter = GetPointListCenter(pathPoints);
            int num = 0;
            if (TryCreatePointDistanceDimension(model, first, second, pointListCenter, "left split endpoint"))
            {
                num++;
            }
            if (TryCreatePointDistanceDimension(model, first2, second2, pointListCenter, "right split endpoint"))
            {
                num++;
            }
            try
            {
                model.ClearSelection2(All: true);
            }
            catch
            {
            }
            return num;
        }

        private bool TryCreatePointDistanceDimension(ModelDoc2 model, SketchPoint first, SketchPoint second, double[] pathCenter, string label)
        {
            if (model == null || first == null || second == null)
            {
                Debug.WriteLine("[MAKE HOLE] Point distance dim skip. Missing point. label=" + label);
                return false;
            }
            double[] array = new double[3] { first.X, first.Y, first.Z };
            double[] array2 = new double[3] { second.X, second.Y, second.Z };
            if (Distance(array, array2) <= 1E-06)
            {
                Debug.WriteLine("[MAKE HOLE] Point distance dim skip. Same point. label=" + label);
                return false;
            }
            try
            {
                model.ClearSelection2(All: true);
                if (!SelectSketchPoint(first, append: false) || !SelectSketchPoint(second, append: true))
                {
                    Debug.WriteLine("[MAKE HOLE] Point distance dim skip. Select failed. label=" + label);
                    model.ClearSelection2(All: true);
                    return false;
                }
                double[] pointDistanceDimensionPosition = GetPointDistanceDimensionPosition(array, array2, pathCenter);
                // Sketch point coordinates are local; dimension text uses model coordinates.
                pointDistanceDimensionPosition = SketchPointToModelPoint(GetActiveSketch(model), pointDistanceDimensionPosition, log: false);
                bool previousValue;
                bool shouldRestore = TrySetInputDimensionOnCreate(model, enabled: false, out previousValue);
                object obj = null;
                try
                {
                    obj = model.AddDimension2(pointDistanceDimensionPosition[0], pointDistanceDimensionPosition[1], pointDistanceDimensionPosition[2]);
                }
                finally
                {
                    RestoreInputDimensionOnCreate(model, shouldRestore, previousValue);
                }
                DisplayDimension displayDimension = obj as DisplayDimension;
                TrySetMakeHoleDimensionPosition(displayDimension, pointDistanceDimensionPosition);
                Dimension dimension = null;
                if (displayDimension != null)
                {
                    try
                    {
                        dimension = displayDimension.GetDimension2(0);
                    }
                    catch
                    {
                    }
                }
                double num = 0.0;
                try
                {
                    num = ((dimension == null) ? (Distance(array, array2) * 1000.0) : (dimension.SystemValue * 1000.0));
                }
                catch
                {
                    num = Distance(array, array2) * 1000.0;
                }
                bool result = obj != null;
                Debug.WriteLine("[MAKE HOLE] Point distance dim created. ok=" + result + ", label=" + label + ", value=" + num.ToString("0.###", CultureInfo.InvariantCulture) + "mm");
                model.ClearSelection2(All: true);
                return result;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Point distance dim failed. label=" + label + ", error=" + ex.Message);
                try
                {
                    model.ClearSelection2(All: true);
                }
                catch
                {
                }
                return false;
            }
        }

        private double[] GetPointDistanceDimensionPosition(double[] first, double[] second, double[] pathCenter)
        {
            double[] left = Scale(Add(first, second), 0.5);
            double[] array = Normalize(Subtract(second, first));
            double[] array2 = ((array == null) ? null : Normalize(Cross(array, new double[3] { 0.0, 0.0, 1.0 })));
            if (array2 == null)
            {
                array2 = ((array != null) ? Normalize(Cross(array, new double[3] { 0.0, 1.0, 0.0 })) : new double[3] { 0.0, 1.0, 0.0 });
            }
            if (array2 == null)
            {
                array2 = new double[3] { 0.0, 1.0, 0.0 };
            }
            if (IsPoint(pathCenter))
            {
                double[] right = Subtract(left, pathCenter);
                if (Dot(array2, right) < 0.0)
                {
                    array2 = Scale(array2, -1.0);
                }
            }
            return Add(left, Scale(array2, 0.004));
        }

        private double[] GetPointListCenter(List<double[]> points)
        {
            if (points == null || points.Count == 0)
            {
                return null;
            }
            double[] array = new double[3];
            int num = 0;
            foreach (double[] point in points)
            {
                if (IsPoint(point))
                {
                    array = Add(array, point);
                    num++;
                }
            }
            return (num == 0) ? null : Scale(array, 1.0 / (double)num);
        }


        private SketchPoint TryCreateSeedPatternPointInActiveSketch(ModelDoc2 model, List<double[]> holePoints)
        {
            return TryCreateSeedPatternPointLockedToPath(
                model,
                holePoints,
                null);
        }

        private SketchPoint TryCreateSeedPatternPointLockedToPath(
            ModelDoc2 model,
            List<double[]> holePoints,
            List<SketchSegment> pathSegments)
        {
            if (model == null || holePoints == null || holePoints.Count == 0)
            {
                return null;
            }

            double[] target = holePoints[0];
            if (!IsPoint(target))
            {
                return null;
            }

            SketchPoint seedPoint = null;

            try
            {
                seedPoint = model.SketchManager.CreatePoint(
                    target[0],
                    target[1],
                    target[2]);

                if (seedPoint == null)
                {
                    Debug.WriteLine("[MAKE HOLE] Seed point create failed: CreatePoint returned null.");
                    return null;
                }

                Debug.WriteLine("[MAKE HOLE] Seed pattern point created at ("
                    + (target[0] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                    + ","
                    + (target[1] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                    + ","
                    + (target[2] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                    + ")");

                bool relationAdded = false;

                // Uu tien khoa point vao ENDPOINT cua path.
                double endpointDistance;
                SketchPoint pathEndpoint = FindNearestPathEndpoint(
                    pathSegments,
                    target,
                    out endpointDistance);

                const double endpointToleranceM = 0.002;

                if (pathEndpoint != null
                    && endpointDistance <= endpointToleranceM)
                {
                    model.ClearSelection2(All: true);

                    bool seedSelected = SelectSketchPoint(
                        seedPoint,
                        append: false);

                    bool endpointSelected = SelectSketchPoint(
                        pathEndpoint,
                        append: true);

                    Debug.WriteLine("[MAKE HOLE] Seed->path endpoint select."
                        + " seed=" + seedSelected
                        + ", endpoint=" + endpointSelected
                        + ", gap="
                        + (endpointDistance * 1000.0).ToString(
                            "0.###",
                            CultureInfo.InvariantCulture)
                        + "mm");

                    if (seedSelected && endpointSelected)
                    {
                        model.SketchAddConstraints("sgCOINCIDENT");
                        relationAdded = true;

                        Debug.WriteLine(
                            "[MAKE HOLE] Seed point COINCIDENT with PATH ENDPOINT.");
                    }
                }

                // Fallback: point-on-curve.
                if (!relationAdded
                    && pathSegments != null
                    && pathSegments.Count > 0)
                {
                    SketchSegment nearestSegment =
                        FindNearestSketchSegment(
                            pathSegments,
                            target);

                    if (nearestSegment != null)
                    {
                        model.ClearSelection2(All: true);

                        bool seedSelected = SelectSketchPoint(
                            seedPoint,
                            append: false);

                        bool segmentSelected = SelectSketchSegment(
                            nearestSegment,
                            append: true);

                        Debug.WriteLine("[MAKE HOLE] Seed->path curve select."
                            + " seed=" + seedSelected
                            + ", segment=" + segmentSelected);

                        if (seedSelected && segmentSelected)
                        {
                            model.SketchAddConstraints("sgCOINCIDENT");
                            relationAdded = true;

                            Debug.WriteLine(
                                "[MAKE HOLE] Seed point COINCIDENT ON PATH CURVE.");
                        }
                    }
                }

                if (!relationAdded)
                {
                    Debug.WriteLine(
                        "[MAKE HOLE] WARNING: Seed point created but COINCIDENT relation was not added.");
                }

                model.ClearSelection2(All: true);
                model.EditRebuild3();

                return seedPoint;
            }
            catch (Exception ex)
            {
                Debug.WriteLine(
                    "[MAKE HOLE] Seed point lock-to-path failed: "
                    + ex.GetType().Name
                    + " - "
                    + ex.Message);

                try
                {
                    model.ClearSelection2(All: true);
                }
                catch
                {
                }

                return seedPoint;
            }
        }

        private SketchPoint FindNearestPathEndpoint(
            List<SketchSegment> segments,
            double[] target,
            out double bestDistance)
        {
            bestDistance = double.MaxValue;

            if (segments == null
                || segments.Count == 0
                || !IsPoint(target))
            {
                return null;
            }

            SketchPoint bestPoint = null;

            foreach (SketchSegment segment in segments)
            {
                if (segment == null)
                {
                    continue;
                }

                SketchPoint startPoint = null;
                SketchPoint endPoint = null;

                try
                {
                    startPoint = TryCall(
                        segment,
                        "GetStartPoint2") as SketchPoint;
                }
                catch
                {
                }

                try
                {
                    endPoint = TryCall(
                        segment,
                        "GetEndPoint2") as SketchPoint;
                }
                catch
                {
                }

                SketchPoint[] candidates =
                    new SketchPoint[2]
                    {
                    startPoint,
                    endPoint
                    };

                foreach (SketchPoint candidate in candidates)
                {
                    if (candidate == null)
                    {
                        continue;
                    }

                    double[] coordinates =
                        GetSketchPointCoordinates(candidate);

                    if (!IsPoint(coordinates))
                    {
                        continue;
                    }

                    double distance =
                        Distance(coordinates, target);

                    if (distance < bestDistance)
                    {
                        bestDistance = distance;
                        bestPoint = candidate;
                    }
                }
            }

            Debug.WriteLine("[MAKE HOLE] Nearest path endpoint."
                + " found=" + (bestPoint != null)
                + ", gap="
                + ((bestDistance == double.MaxValue)
                    ? "n/a"
                    : (bestDistance * 1000.0).ToString(
                        "0.###",
                        CultureInfo.InvariantCulture)
                        + "mm"));

            return bestPoint;
        }

        private SketchPoint CreateStandaloneSeedPatternPoint(ModelDoc2 model, List<double[]> holePoints)
        {
            if (model == null || holePoints == null || holePoints.Count == 0 || !IsPoint(holePoints[0]))
            {
                return null;
            }
            double[] target = holePoints[0];
            SketchPoint seedPoint = null;
            bool sketchOpened = false;
            try
            {
                TryDeleteFeatureByName(model, "MH-SEED");
                model.ClearSelection2(All: true);
                model.SketchManager.Insert3DSketch(UpdateEditRebuild: true);
                sketchOpened = true;
                Sketch seedSketch = GetActiveSketch(model);
                seedPoint = model.SketchManager.CreatePoint(target[0], target[1], target[2]);
                Feature seedFeature = GetSketchFeature(model, seedSketch);
                if (seedFeature != null)
                {
                    seedFeature.Name = "MH-SEED";
                }
                Debug.WriteLine("[MAKE HOLE] Standalone seed sketch created. point=" + (seedPoint != null) + ", feature=" + ((seedFeature == null) ? "null" : SafeFeatureName(seedFeature)) + ", position=(" + (target[0] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "," + (target[1] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "," + (target[2] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + ")");
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Standalone seed sketch failed: " + ex.Message);
                seedPoint = null;
            }
            finally
            {
                if (sketchOpened)
                {
                    try
                    {
                        model.SketchManager.Insert3DSketch(UpdateEditRebuild: true);
                    }
                    catch
                    {
                    }
                }
                try
                {
                    model.ClearSelection2(All: true);
                }
                catch
                {
                }
            }
            return seedPoint;
        }

        private List<SketchPoint> CreateHoleSketchPoints(ModelDoc2 model, List<double[]> holePoints)
        {
            List<SketchPoint> list = new List<SketchPoint>();
            if (model == null || holePoints == null)
            {
                return list;
            }
            foreach (double[] holePoint in holePoints)
            {
                if (!IsPoint(holePoint))
                {
                    continue;
                }
                try
                {
                    SketchPoint sketchPoint = model.SketchManager.CreatePoint(holePoint[0], holePoint[1], holePoint[2]);
                    if (sketchPoint != null)
                    {
                        list.Add(sketchPoint);
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("[MAKE HOLE] Create hole sketch point failed: " + ex.Message);
                }
            }
            Debug.WriteLine("[MAKE HOLE] Created hole sketch points=" + list.Count);
            return list;
        }

        private List<SketchPoint> CreateSeedHoleSketchPoint(ModelDoc2 model, List<double[]> holePoints)
        {
            List<SketchPoint> list = new List<SketchPoint>();
            if (model == null || holePoints == null || holePoints.Count == 0)
            {
                return list;
            }
            double[] array = holePoints[0];
            if (!IsPoint(array))
            {
                return list;
            }
            try
            {
                SketchPoint sketchPoint = model.SketchManager.CreatePoint(array[0], array[1], array[2]);
                if (sketchPoint != null)
                {
                    list.Add(sketchPoint);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Create seed hole sketch point failed: " + ex.Message);
            }
            Debug.WriteLine("[MAKE HOLE] Created seed hole sketch point=" + list.Count + ", plannedPatternCount=" + holePoints.Count);
            return list;
        }

        private void StorePendingHoleWizardSeedPoint(List<double[]> holePoints)
        {
            pendingHoleWizardSeedPoint = null;
            if (holePoints == null || holePoints.Count == 0)
            {
                Debug.WriteLine("[MAKE HOLE] No pending HoleWizard seed point.");
                return;
            }
            double[] array = holePoints[0];
            if (!IsPoint(array))
            {
                Debug.WriteLine("[MAKE HOLE] Pending HoleWizard seed point is invalid.");
                return;
            }
            pendingHoleWizardSeedPoint = new double[3]
            {
            array[0],
            array[1],
            array[2]
            };
            Debug.WriteLine("[MAKE HOLE] Stored pending HoleWizard seed point. plannedPatternCount=" + holePoints.Count + ", x=" + (array[0] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm, y=" + (array[1] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm, z=" + (array[2] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm");
        }

        private bool TryPlacePendingHoleWizardPoint(ModelDoc2 model)
        {
            if (model == null || pendingHoleWizardSeedPoint == null)
            {
                return false;
            }
            double[] array = pendingHoleWizardSeedPoint;
            Debug.WriteLine("[MAKE HOLE] Skip CreatePoint in HoleWizard PM to avoid SolidWorks AccessViolation. Pending point=" + (array[0] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + ", " + (array[1] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + ", " + (array[2] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm");
            return false;
        }

        private Feature TryCreateCircleHoleWizard(ModelDoc2 model, Face2 face, List<SketchPoint> holePoints, MakeHoleOptions options)
        {
            if (model == null || face == null || holePoints == null || holePoints.Count == 0 || options == null)
            {
                Debug.WriteLine("[MAKE HOLE] Skip Hole Wizard. Missing face or hole points.");
                return null;
            }
            model.ClearSelection2(All: true);
            bool flag = SelectFace(face, append: false);
            int num = 0;
            foreach (SketchPoint holePoint in holePoints)
            {
                if (SelectSketchPoint(holePoint, append: true))
                {
                    num++;
                }
            }
            Debug.WriteLine("[MAKE HOLE] HoleWizard selection. face=" + flag + ", points=" + num);
            if (!flag || num == 0)
            {
                return null;
            }
            double diameter = options.DiameterMm / 1000.0;
            Debug.WriteLine("[MAKE HOLE] Skip HW2024 CreateDefinition path. InitializeHole causes SolidWorks AccessViolation on this case.");
            Feature feature = TryCallHoleWizard5(model, (int)swWzdGeneralHoleTypes_e.swWzdHole, diameter);
            try
            {
                if (feature != null)
                {
                    feature.Name = "TAI_MAKE_HOLE_CIRCLE_" + options.DiameterMm.ToString("0.###", CultureInfo.InvariantCulture);
                    Debug.WriteLine("[MAKE HOLE] HoleWizard created: " + feature.Name);
                }
                else
                {
                    Debug.WriteLine("[MAKE HOLE] HoleWizard returned null with face+point. Try face-only diagnostic.");
                    model.ClearSelection2(All: true);
                    if (SelectFace(face, append: false))
                    {
                        Feature feature2 = TryCallHoleWizard5(model, (int)swWzdGeneralHoleTypes_e.swWzdHole, diameter);
                        if (feature2 != null)
                        {
                            feature2.Name = "TAI_MAKE_HOLE_FACE_ONLY_TEST";
                            Debug.WriteLine("[MAKE HOLE] HoleWizard face-only diagnostic created. Position point selection is the issue.");
                            return feature2;
                        }
                    }
                    Debug.WriteLine("[MAKE HOLE] HoleWizard face-only diagnostic also returned null.");
                    TryStartHoleWizardCommand(model, face, options.UsePlanarHoleWizard);
                }
                return feature;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] HoleWizard failed: " + ex.Message);
                return null;
            }
        }

        private Feature TryCreateHoleWizardDefinition2024(ModelDoc2 model, Face2 face, SketchPoint point, MakeHoleOptions options)
        {
            if (model == null || face == null || point == null || options == null)
            {
                return null;
            }
            IWizardHoleFeatureData2 data = null;
            try
            {
                object obj = model.FeatureManager.CreateDefinition(25);
                data = obj as IWizardHoleFeatureData2;
                Debug.WriteLine("[MAKE HOLE] HW2024 CreateDefinition. data=" + ((data == null) ? "null" : "ok"));
                if (data == null)
                {
                    return null;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] HW2024 CreateDefinition failed: " + ex.Message);
                return null;
            }
            double diameter = options.DiameterMm / 1000.0;
            try
            {
                data.InitializeHole(25, 1, 39, "", 1);
                Debug.WriteLine("[MAKE HOLE] HW2024 InitializeHole ok.");
            }
            catch (Exception ex2)
            {
                Debug.WriteLine("[MAKE HOLE] HW2024 InitializeHole failed: " + ex2.Message);
            }
            TrySetHoleWizardValue("Face", delegate
            {
                data.Face = face;
            });
            TrySetHoleWizardValue("IFace", delegate
            {
                data.IFace = face;
            });
            TrySetHoleWizardValue("IVertex", delegate
            {
                try
                {
                    var prop = data.GetType().GetProperty("IVertex");
                    if (prop != null && prop.CanWrite)
                    {
                        prop.SetValue(data, point, null);
                    }
                }
                catch { }
            });
            TrySetHoleWizardValue("Type", delegate
            {
                data.Type = 25;
            });
            TrySetHoleWizardValue("Standard", delegate
            {
                data.Standard = "Ansi Metric";
            });
            TrySetHoleWizardValue("Standard2", delegate
            {
                data.Standard2 = 1;
            });
            TrySetHoleWizardValue("FastenerType", delegate
            {
                data.FastenerType = "";
            });
            TrySetHoleWizardValue("FastenerType2", delegate
            {
                data.FastenerType2 = 39;
            });
            TrySetHoleWizardValue("EndCondition", delegate
            {
                data.EndCondition = 1;
            });
            TrySetHoleWizardValue("Diameter", delegate
            {
                data.Diameter = diameter;
            });
            TrySetHoleWizardValue("HoleDiameter", delegate
            {
                data.HoleDiameter = diameter;
            });
            TrySetHoleWizardValue("ThruHoleDiameter", delegate
            {
                data.ThruHoleDiameter = diameter;
            });
            TrySetHoleWizardValue("Depth", delegate
            {
                data.Depth = 0.01;
            });
            TrySetHoleWizardValue("HoleDepth", delegate
            {
                data.HoleDepth = 0.01;
            });
            TrySetHoleWizardValue("ThruHoleDepth", delegate
            {
                data.ThruHoleDepth = 0.01;
            });
            try
            {
                Feature feature = model.FeatureManager.CreateFeature(data);
                Debug.WriteLine("[MAKE HOLE] HW2024 CreateFeature. feature=" + ((feature == null) ? "null" : "ok"));
                if (feature != null)
                {
                    feature.Name = "TAI_MAKE_HOLE_HW_" + options.DiameterMm.ToString("0.###", CultureInfo.InvariantCulture);
                    return feature;
                }
            }
            catch (Exception ex3)
            {
                Debug.WriteLine("[MAKE HOLE] HW2024 CreateFeature failed: " + ex3.Message);
            }
            return null;
        }

        private void TrySetHoleWizardValue(string name, Action setter)
        {
            try
            {
                setter();
                Debug.WriteLine("[MAKE HOLE] HW2024 set " + name + " ok.");
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] HW2024 set " + name + " failed: " + ex.Message);
            }
        }

        private bool TryStartHoleWizardCommand(ModelDoc2 model, Face2 face, bool usePlanarHoleWizard)
        {
            holeWizardCommandStarted = false;
            if (model == null)
            {
                return false;
            }
            try
            {
                model.ClearSelection2(All: true);
                // Leave the selection empty for the original 3D placement flow.
                // A face preselected here locks Hole Wizard to planar placement.
                bool planarFaceSelected = false;
                if (usePlanarHoleWizard && IsPlanarFace(face))
                {
                    try
                    {
                        planarFaceSelected = SelectFace(face, append: false);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine("[MAKE HOLE] Hole Wizard planar face selection failed: " + ex.Message);
                    }
                    if (!planarFaceSelected)
                    {
                        model.ClearSelection2(All: true);
                    }
                }
                string slotSchemeDiagnostic;
                SlotSchemeOverride.TryApplyOverallDefault(swApp, out slotSchemeDiagnostic);
                Debug.WriteLine("[MAKE HOLE] " + slotSchemeDiagnostic);
                bool result = (holeWizardCommandStarted = model.Extension.RunCommand(39, "Hole Wizard"));
                Debug.WriteLine("[MAKE HOLE] RunCommand HoleWizard. started=" + result
                    + ", requestedMode=" + (usePlanarHoleWizard ? "2D/Slot" : "3D")
                    + ", planarFaceSelected=" + planarFaceSelected);
                return result;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] RunCommand HoleWizard failed: " + ex.Message);
                return false;
            }
        }

        private void BeginHybridHoleWizard(ModelDoc2 model, Face2 face, Sketch activeSketch, List<SketchSegment> patternSegments, int holePointCount, MakeHoleOptions options, bool useDirectMeasuredLengthExpression = false, string precreatedPatternLengthDimensionName = null)
        {
            if (model != null && face != null && options != null)
            {
                Feature sketchFeature = GetSketchFeature(model, activeSketch);
                if (sketchFeature == null || string.IsNullOrWhiteSpace(SafeFeatureName(sketchFeature)))
                {
                    Debug.WriteLine("[MAKE HOLE] Hybrid start failed. Cannot resolve the feature that owns the active offset sketch.");
                    MessageBox.Show("Khong xac dinh duoc sketch offset vua tao. Da dung lenh de tranh chon nham duong pattern.", "Make Hole", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
                    return;
                }
                pendingHybridPattern = true;
                pendingSplinePattern = IsSplineFlowDirection(options.Direction);
                pendingPatternCount = ((lastCalculatedPatternCount > 1) ? lastCalculatedPatternCount : Math.Max(2, holePointCount));
                pendingPatternSpacing = ((lastCalculatedPatternSpacing > 1E-06) ? lastCalculatedPatternSpacing : Math.Max(0.001, options.PitchMm / 1000.0));
                pendingPatternSketchName = SafeFeatureName(sketchFeature);
                pendingPatternMaxPitchMm = Math.Max(0.001, options.PitchMm);
                pendingPatternLengthIsExpression = false;
                if (!useDirectMeasuredLengthExpression && !string.IsNullOrWhiteSpace(precreatedPatternLengthDimensionName))
                {
                    trackedLengthUsesVariable = false;
                    pendingPatternLengthDimensionName = precreatedPatternLengthDimensionName;
                    Debug.WriteLine("[MAKE HOLE] Pattern length reference uses precreated sketch dimension: " + precreatedPatternLengthDimensionName);
                }
                else
                {
                    pendingPatternLengthDimensionName = (useDirectMeasuredLengthExpression ? TryCreateMeasuredLengthExpression() : TryCreatePatternLengthReference(model, patternSegments));
                }
                featureNamesBeforeHoleWizard = CollectFeatureNames(model);
                pendingPaintFeatureName = BuildPaintFeatureName(options);
                pendingHoleLabel = options.HoleLabel;
                pendingHoleFamilyId = string.IsNullOrWhiteSpace(pendingHoleLabel)
                    ? null : Guid.NewGuid().ToString("N");
                pendingPaintRename = !string.IsNullOrWhiteSpace(pendingPaintFeatureName);
                Debug.WriteLine("[MAKE HOLE] Hybrid pending. count=" + pendingPatternCount + ", spacing=" + (pendingPatternSpacing * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm, sketch=" + pendingPatternSketchName + ", lengthDim=" + pendingPatternLengthDimensionName + ", featureCountBefore=" + ((featureNamesBeforeHoleWizard != null) ? featureNamesBeforeHoleWizard.Count : 0));
                bool started = TryStartHoleWizardCommand(model, face, options.UsePlanarHoleWizard);
                Debug.WriteLine("[MAKE HOLE] Hybrid open HoleWizard. started=" + started + ", paint=" + pendingPaintRename + ", paintName=" + (pendingPaintFeatureName ?? ""));
                if (started)
                {
                    StartPendingPaintRenameMonitor();
                }
            }
        }

        private double[] GetCurveLengthDimensionPosition(List<double[]> points, double[] preferredPoint)
        {
            if (points == null || points.Count == 0)
            {
                return null;
            }
            points = points.Where(IsPoint).ToList();
            if (points.Count == 0)
            {
                return null;
            }
            List<double> cumulative = BuildCumulativeLengths(points);
            double halfway = cumulative[cumulative.Count - 1] * 0.5;
            int index = cumulative.FindIndex(distance => distance >= halfway);
            double[] point = InterpolateByDistance(points, cumulative, halfway);
            double[] tangent = GetSampleTangent(points, index);
            if (IsPoint(preferredPoint))
            {
                double best = double.MaxValue;
                for (int i = 1; i < points.Count; i++)
                {
                    double[] delta = Subtract(points[i], points[i - 1]);
                    double lengthSquared = Dot(delta, delta);
                    if (lengthSquared <= 1E-14)
                    {
                        continue;
                    }
                    double fraction = Math.Max(0.0, Math.Min(1.0, Dot(Subtract(preferredPoint, points[i - 1]), delta) / lengthSquared));
                    double[] projectedPoint = Add(points[i - 1], Scale(delta, fraction));
                    double distance = Distance(projectedPoint, preferredPoint);
                    if (distance < best)
                    {
                        best = distance;
                        index = i;
                        point = projectedPoint;
                        tangent = Normalize(delta);
                    }
                }
            }
            double[] offset = ((tangent == null) ? null : Normalize(Cross(tangent, new double[3] { 0.0, 0.0, 1.0 })));
            if (offset == null)
            {
                offset = ((tangent != null) ? Normalize(Cross(tangent, new double[3] { 0.0, 1.0, 0.0 })) : null);
            }
            if (offset == null)
            {
                offset = new double[3] { 0.0, 1.0, 0.0 };
            }
            double[] result = Add(point, Scale(offset, 0.004));
            Debug.WriteLine("[MAKE HOLE] Length dim position. pointIndex=" + index + ", nearClick=" + IsPoint(preferredPoint));
            return result;
        }
        private List<double[]> GetDimensionSegmentPoints(SketchSegment segment)
        {
            // GetCurve can return an unbounded line (-10000..10000 m), not
            // the visible sketch segment. Only use its actual trimmed span.
            try
            {
                double[] start = GetSketchPointCoordinates(TryCall(segment, "GetStartPoint2"));
                double[] end = GetSketchPointCoordinates(TryCall(segment, "GetEndPoint2"));
                if (IsPoint(start) && IsPoint(end) && Distance(start, end) > 1E-07)
                {
                    if (segment.GetType() == (int)swSketchSegments_e.swSketchLINE)
                    {
                        return new List<double[]> { start, end };
                    }
                    Curve curve = segment.GetCurve() as Curve;
                    if (curve != null)
                    {
                        if (!curve.IsTrimmedCurve())
                        {
                            Curve underlying = curve;
                            curve = null;
                            double segmentLength = segment.GetLength();
                            foreach (double[][] bounds in new[] { new[] { start, end }, new[] { end, start } })
                            {
                                Curve trimmed = underlying.CreateTrimmedCurve2(bounds[0][0], bounds[0][1], bounds[0][2], bounds[1][0], bounds[1][1], bounds[1][2]);
                                if (trimmed != null && trimmed.GetEndParams(out var firstParameter, out var lastParameter, out var _, out var _)
                                    && Math.Abs(trimmed.GetLength3(firstParameter, lastParameter) - segmentLength) <= Math.Max(1E-07, segmentLength * 1E-06))
                                {
                                    curve = trimmed;
                                    break;
                                }
                            }
                        }
                        if (TryGetCurveGeometry(curve, out var geometry))
                        {
                            return SampleCurve(geometry, 32);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Dimension segment bounds fallback: " + ex.Message);
            }
            return GetSketchSegmentPointsFallback(segment);
        }

        private string TryCreateCurveLengthDimension(ModelDoc2 model, List<SketchSegment> segments)
        {
            if (model == null || segments == null || segments.Count == 0)
            {
                return null;
            }
            // AddDimension2 outside an active sketch creates RD*@Annotations, which evaluates
            // after features and lags Curve Driven Pattern by one rebuild.
            if (GetActiveSketch(model) == null)
            {
                Debug.WriteLine("[MAKE HOLE] Length dimension skip. No active sketch (avoiding RD@Annotations).");
                return null;
            }
            SketchSegment sketchSegment = FindLongestSketchSegment(segments);
            if (sketchSegment == null)
            {
                return null;
            }
            try
            {
                List<double[]> list = GetDimensionSegmentPoints(sketchSegment);
                if (list == null || list.Count < 2)
                {
                    Debug.WriteLine("[MAKE HOLE] Length dimension skip. No segment points.");
                    return null;
                }
                Sketch dimensionSketch = sketchSegment.GetSketch() as Sketch ?? GetActiveSketch(model);
                double[] preferredSketchPoint = ModelPointToSketchPoint(dimensionSketch, lastMakeHoleSidePoint, log: false);
                double[] array = GetCurveLengthDimensionPosition(list, preferredSketchPoint);
                if (!IsPoint(array))
                {
                    array = Scale(Add(list[0], list[list.Count - 1]), 0.5);
                }
                array = SketchPointToModelPoint(dimensionSketch, array, log: false);
                model.ClearSelection2(All: true);
                if (!SelectSketchSegment(sketchSegment, append: false))
                {
                    Debug.WriteLine("[MAKE HOLE] Length dimension skip. Select segment failed.");
                    return null;
                }
                DisplayDimension val = null;
                bool pathLengthDimension = false;
                bool isArcSegment = false;
                bool isLineSegment = false;
                try
                {
                    int segType = sketchSegment.GetType();
                    isArcSegment = segType == (int)swSketchSegments_e.swSketchARC;
                    isLineSegment = segType == (int)swSketchSegments_e.swSketchLINE;
                }
                catch
                {
                }
                bool prevInputDim;
                bool restoreInputDim = TrySetInputDimensionOnCreate(model, enabled: false, out prevInputDim);
                bool prevOverdefPrompt = false;
                bool prevOverdefDriven = false;
                bool restoreOverdefPrefs = false;
                try
                {
                    if (swApp != null)
                    {
                        prevOverdefPrompt = swApp.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swSketchOverdefiningDimsPromptToSetState);
                        prevOverdefDriven = swApp.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swSketchOverdefiningDimsSetDrivenByDefault);
                        swApp.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swSketchOverdefiningDimsPromptToSetState, false);
                        swApp.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swSketchOverdefiningDimsSetDrivenByDefault, true);
                        restoreOverdefPrefs = true;
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("[MAKE HOLE] Suppress overdefining prompt failed: " + ex.Message);
                }
                try
                {
                    // Skip AddPathLengthDim for arcs and lines: when it returns null it leaves
                    // the Path Length command active (runCmd=-999), which blocks SketchPoint.Select4.
                    if (isArcSegment && sketchSegment is SketchArc arcSeg && arcSeg.IsCircle() == 0)
                    {
                        SketchPoint arcStart = arcSeg.GetStartPoint2() as SketchPoint;
                        SketchPoint arcEnd = arcSeg.GetEndPoint2() as SketchPoint;
                        if (arcStart != null && arcEnd != null)
                        {
                            model.ClearSelection2(All: true);
                            if (SelectSketchPoint(arcStart, append: false)
                                && SelectSketchPoint(arcEnd, append: true)
                                && SelectSketchSegment(sketchSegment, append: true))
                            {
                                val = model.AddDimension2(array[0], array[1], array[2]) as DisplayDimension;
                            }
                            if (val == null)
                            {
                                model.ClearSelection2(All: true);
                                if (SelectSketchSegment(sketchSegment, append: false)
                                    && SelectSketchPoint(arcStart, append: true)
                                    && SelectSketchPoint(arcEnd, append: true))
                                {
                                    val = model.AddDimension2(array[0], array[1], array[2]) as DisplayDimension;
                                }
                            }
                            Debug.WriteLine("[MAKE HOLE] Length dimension uses arc-length AddDimension2. ok=" + (val != null));
                        }
                    }
                    else if (!isArcSegment && !isLineSegment)
                    {
                        try
                        {
                            val = model.Extension.AddPathLengthDim(array[0], array[1], array[2]) as DisplayDimension;
                            pathLengthDimension = val != null;
                            Debug.WriteLine("[MAKE HOLE] AddPathLengthDim result=" + pathLengthDimension);
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine("[MAKE HOLE] AddPathLengthDim failed: " + ex.Message);
                        }
                    }
                    if (val == null && !isArcSegment)
                    {
                        model.ClearSelection2(All: true);
                        if (!SelectSketchSegment(sketchSegment, append: false))
                        {
                            Debug.WriteLine("[MAKE HOLE] Length dimension fallback skip. Select segment failed.");
                            return null;
                        }
                        val = model.AddDimension2(array[0], array[1], array[2]) as DisplayDimension;
                        Debug.WriteLine("[MAKE HOLE] Length dimension fallback uses AddDimension2.");
                    }
                }
                finally
                {
                    if (restoreOverdefPrefs && swApp != null)
                    {
                        try
                        {
                            swApp.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swSketchOverdefiningDimsPromptToSetState, prevOverdefPrompt);
                            swApp.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swSketchOverdefiningDimsSetDrivenByDefault, prevOverdefDriven);
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine("[MAKE HOLE] Restore overdefining prompt failed: " + ex.Message);
                        }
                    }
                    RestoreInputDimensionOnCreate(model, restoreInputDim, prevInputDim);
                }
                DisplayDimension displayDimension = val;
                Dimension dimension = null;
                if (displayDimension != null)
                {
                    try
                    {
                        dimension = displayDimension.GetDimension2(0);
                    }
                    catch
                    {
                    }
                }
                if (dimension == null && (object)val != null)
                {
                    try
                    {
                        dimension = val.GetDimension2(0) as Dimension;
                    }
                    catch
                    {
                    }
                }
                if (dimension != null)
                {
                    try
                    {
                        dimension.DrivenState = (int)swDimensionDrivenState_e.swDimensionDriven;
                        Debug.WriteLine("[MAKE HOLE] Length dimension set to driven/reference.");
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine("[MAKE HOLE] Set length dimension driven failed: " + ex.Message);
                    }
                }
                TrySetMakeHoleDimensionPosition(displayDimension, array);
                string equationDimensionName = GetEquationDimensionName(dimension);
                double dimensionMm = 0.0;
                try
                {
                    dimensionMm = ((dimension == null) ? 0.0 : (dimension.SystemValue * 1000.0));
                }
                catch
                {
                }
                bool isWrongDimType = false;
                if (displayDimension != null)
                {
                    try
                    {
                        int dimType = displayDimension.Type2;
                        isWrongDimType = dimType == (int)swDimensionType_e.swRadialDimension
                            || dimType == (int)swDimensionType_e.swDiameterDimension
                            || dimType == (int)swDimensionType_e.swAngularDimension
                            || (isArcSegment && dimType != (int)swDimensionType_e.swArcLengthDimension);
                    }
                    catch
                    {
                    }
                }
                double expectedMm = ((lastCalculatedPatternUsableLength > 1E-06) ? (lastCalculatedPatternUsableLength * 1000.0) : 0.0);
                if (isWrongDimType || IsBadCurveLengthDimension(equationDimensionName, dimensionMm, expectedMm))
                {
                    Debug.WriteLine("[MAKE HOLE] Length dimension rejected and removed. type=" + (pathLengthDimension ? "PathLength" : "Fallback") + ", wrongDimType=" + isWrongDimType + ", name=" + equationDimensionName + ", value=" + dimensionMm.ToString("0.###", CultureInfo.InvariantCulture) + "mm, expected=" + expectedMm.ToString("0.###", CultureInfo.InvariantCulture) + "mm");
                    TryDeleteDisplayDimension(model, displayDimension);
                    model.ClearSelection2(All: true);
                    return null;
                }
                Debug.WriteLine("[MAKE HOLE] Length dimension created and kept visible. type=" + (pathLengthDimension ? "PathLength" : "Fallback") + ", name=" + equationDimensionName + ", value=" + dimensionMm.ToString("0.###", CultureInfo.InvariantCulture) + "mm");
                model.ClearSelection2(All: true);
                return equationDimensionName;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Length dimension create failed: " + ex.Message);
                try
                {
                    model.ClearSelection2(All: true);
                }
                catch
                {
                }
                return null;
            }
        }

        private void TrySetMakeHoleDimensionPosition(DisplayDimension displayDimension, double[] modelPosition)
        {
            if (displayDimension == null || !IsPoint(modelPosition))
            {
                return;
            }
            try
            {
                Annotation annotation = displayDimension.GetAnnotation() as Annotation;
                bool moved = annotation != null && annotation.SetPosition2(modelPosition[0], modelPosition[1], modelPosition[2]);
                Debug.WriteLine("[MAKE HOLE] Dimension text positioned near path. ok=" + moved);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Dimension text position failed: " + ex.Message);
            }
        }

        private bool TryHideReferenceLengthDimension(ModelDoc2 model, DisplayDimension displayDimension)
        {
            if (model == null || displayDimension == null)
            {
                return false;
            }
            try
            {
                Annotation annotation = displayDimension.GetAnnotation() as Annotation;
                if (annotation == null)
                {
                    return false;
                }
                try
                {
                    model.ClearSelection2(All: true);
                    if (annotation.Select3(Append: false, null))
                    {
                        model.HideDimension();
                        model.ClearSelection2(All: true);
                        Debug.WriteLine("[MAKE HOLE] Reference length dimension hidden by ModelDoc2.HideDimension.");
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("[MAKE HOLE] HideDimension command failed: " + ex.Message);
                }
                try
                {
                    annotation.Visible = 0;
                    Debug.WriteLine("[MAKE HOLE] Reference length dimension hidden by Visible.");
                    return true;
                }
                catch
                {
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Hide reference length dimension failed: " + ex.Message);
            }
            try
            {
                model.ClearSelection2(All: true);
            }
            catch
            {
            }
            return false;
        }
        private string GetEquationDimensionName(Dimension dimension)
        {
            if (dimension == null)
            {
                return null;
            }
            try
            {
                string text = NormalizeEquationDimensionName(dimension.GetNameForSelection());
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
            catch
            {
            }
            try
            {
                string text2 = NormalizeEquationDimensionName(dimension.FullName);
                if (!string.IsNullOrWhiteSpace(text2))
                {
                    return text2;
                }
            }
            catch
            {
            }
            try
            {
                string name = dimension.Name;
                if (!string.IsNullOrWhiteSpace(name))
                {
                    return name;
                }
            }
            catch
            {
            }
            return null;
        }

        private bool TryRunPendingHybridPattern(ModelDoc2 model)
        {
            if (model == null || !pendingHybridPattern)
            {
                return false;
            }
            Feature feature = FindNewHoleWizardFeature(model);
            if (feature == null)
            {
                Debug.WriteLine("[MAKE HOLE] Hybrid pattern skip. New HoleWizard feature not found.");
                return false;
            }
            TryRenamePendingPaintFeature(model, feature, isPattern: false);
            TrackHoleFeature(feature);
            Sketch sketch = FindSketchByName(model, pendingPatternSketchName);
            List<SketchSegment> usableSketchSegments = GetUsableSketchSegments(sketch);
            Debug.WriteLine("[MAKE HOLE] Hybrid pattern data. seed=" + SafeFeatureName(feature) + ", sketch=" + pendingPatternSketchName + ", resolvedSketch=" + ((sketch == null) ? "null" : "ok") + ", usableSegments=" + usableSketchSegments.Count + ", count=" + pendingPatternCount);
            if (usableSketchSegments.Count == 0)
            {
                MessageBox.Show("Khong tim thay sketch curve de pattern. Hay giu sketch offset trong Feature Tree hoac chon lai edge va tao lai Make Hole.", "Make Hole", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
                return false;
            }
            Feature feature2 = TryCreateSeedCurvePattern(model, feature, usableSketchSegments, pendingPatternCount, new MakeHoleOptions
            {
                PitchMm = pendingPatternSpacing * 1000.0
            });
            if (feature2 == null)
            {
                return false;
            }
            TryRenamePendingPaintFeature(model, feature2, isPattern: true);
            string done = "MAKE HOLE: đã rải " + Math.Max(2, pendingPatternCount) + " lỗ, bước " + (pendingPatternSpacing * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + " mm.";
            ResetPendingMakeHole();
            Debug.WriteLine("[MAKE HOLE] Hybrid pattern completed.");
            // The holes are on the model already: a box here would only cost one more click.
            ShowStatusBarText(done);
            return true;
        }

        private void ShowStatusBarText(string text)
        {
            try
            {
                (swApp?.Frame() as IFrame)?.SetStatusBarText(text);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Status bar text failed: " + ex.Message);
            }
        }

        private void TrackHoleFeature(Feature holeFeature)
        {
            string value = SafeFeatureName(holeFeature);
            if (!string.IsNullOrWhiteSpace(value))
            {
                trackedHoleFeatureName = value;
                Debug.WriteLine("[MAKE HOLE] Track hole feature. holeFeature=" + trackedHoleFeatureName);
            }
        }

        private void ResetPendingMakeHole(bool clearPatternEquation = true)
        {
            pendingHybridPattern = false;
            pendingSplinePattern = false;
            pendingPatternCount = 0;
            pendingPatternSpacing = 0.0;
            lastCalculatedPatternCount = 0;
            lastCalculatedPatternSpacing = 0.0;
            pendingPatternSketchName = null;
            featureNamesBeforeHoleWizard = null;
            pendingHoleWizardSeedPoint = null;
            holeWizardCommandStarted = false;
            if (clearPatternEquation)
            {
                ClearPendingPaintRename();
                StopPendingPatternEquationMonitor();
                pendingPatternEquation = false;
                pendingPatternLengthDimensionName = null;
                pendingPatternLengthIsExpression = false;
                pendingPatternMaxPitchMm = 0.0;
                featureNamesBeforeCurvePattern = null;
            }
            Debug.WriteLine("[MAKE HOLE] Pending command reset.");
        }

        private HashSet<string> CollectFeatureNames(ModelDoc2 model)
        {
            model = GetMakeHoleOwnerModel(model);
            HashSet<string> hashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                for (Feature feature = model.FirstFeature() as Feature; feature != null; feature = feature.GetNextFeature() as Feature)
                {
                    string text = SafeFeatureName(feature);
                    if (!string.IsNullOrEmpty(text))
                    {
                        hashSet.Add(text);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] CollectFeatureNames failed: " + ex.Message);
            }
            return hashSet;
        }

        private Feature FindNewHoleWizardFeature(ModelDoc2 model)
        {
            model = GetMakeHoleOwnerModel(model);
            Feature feature = null;
            try
            {
                for (Feature feature2 = model.FirstFeature() as Feature; feature2 != null; feature2 = feature2.GetNextFeature() as Feature)
                {
                    string text = SafeFeatureName(feature2);
                    string text2 = "";
                    try
                    {
                        text2 = feature2.GetTypeName2() ?? "";
                    }
                    catch
                    {
                    }
                    bool flag = featureNamesBeforeHoleWizard == null || string.IsNullOrEmpty(text) || !featureNamesBeforeHoleWizard.Contains(text);
                    bool flag2 = text2.IndexOf("Hole", StringComparison.OrdinalIgnoreCase) >= 0 || text2.IndexOf("Wzd", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｯ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｯ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｯ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｯ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｯ鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｩ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｯ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｮ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｯ鬯ｯ・ｮ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｷ鬯ｮ・｣鬲・ｼ夲ｽｽ・ｽ繝ｻ・ｨ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｷ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｹ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｩ鬮ｯ譎｢・ｽ・ｷ郢晢ｽｻ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｮ繝ｻ・ｫ郢晢ｽｻ繝ｻ・ｴ鬯ｮ・ｮ隲幢ｽｶ繝ｻ・ｽ繝ｻ・｣驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｩ鬮ｯ譎｢・ｽ・ｷ郢晢ｽｻ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｮ繝ｻ・ｫ郢晢ｽｻ繝ｻ・ｴ鬯ｮ・ｮ隲幢ｽｶ繝ｻ・ｽ繝ｻ・｣驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｨ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｯ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｯ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｩ鬯ｯ・ｮ繝ｻ・ｯ髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｷ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｮ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｫ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｴ鬯ｯ・ｯ繝ｻ・ｮ郢晢ｽｻ繝ｻ・ｮ鬮ｫ・ｲ陝ｷ・｢繝ｻ・ｽ繝ｻ・ｶ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｣鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｯ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｩ鬯ｮ・ｯ隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｷ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｯ繝ｻ・ｮ郢晢ｽｻ繝ｻ・ｫ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｴ鬯ｯ・ｮ繝ｻ・ｮ髫ｲ蟷｢・ｽ・ｶ郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｣鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｩ鬮ｯ譎｢・ｽ・ｷ郢晢ｽｻ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｮ繝ｻ・ｫ郢晢ｽｻ繝ｻ・ｴ鬯ｮ・ｮ隲幢ｽｶ繝ｻ・ｽ繝ｻ・｣驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｴ", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Hole", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (flag)
                    {
                        Debug.WriteLine("[MAKE HOLE] New feature candidate. name=" + text + ", type=" + text2 + ", hole=" + flag2);
                    }
                    if (flag && flag2)
                    {
                        feature = feature2;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] FindNewHoleWizardFeature failed: " + ex.Message);
            }
            Debug.WriteLine("[MAKE HOLE] FindNewHoleWizardFeature result=" + SafeFeatureName(feature));
            return feature;
        }

        private Feature GetSketchFeature(ModelDoc2 model, Sketch sketch)
        {
            model = GetMakeHoleOwnerModel(model);
            if (sketch == null)
            {
                return null;
            }
            if (sketch is Feature directSketchFeature)
            {
                return directSketchFeature;
            }
            if (model == null)
            {
                return null;
            }
            Feature latestSketchFeature = null;
            Feature latestMatchingSketchFeature = null;
            int targetSegmentCount = GetSketchSegments(sketch).Count;
            try
            {
                for (Feature feature = model.FirstFeature() as Feature; feature != null; feature = feature.GetNextFeature() as Feature)
                {
                    Sketch sketch2 = null;
                    try
                    {
                        sketch2 = feature.GetSpecificFeature2() as Sketch;
                    }
                    catch
                    {
                    }
                    if (sketch2 != null && IsSameComObject(sketch2, sketch))
                    {
                        Debug.WriteLine("[MAKE HOLE] Resolved active sketch feature=" + SafeFeatureName(feature));
                        return feature;
                    }
                    if (sketch2 != null && !string.Equals(SafeFeatureName(feature), "MH-DIR", StringComparison.OrdinalIgnoreCase))
                    {
                        int candidateSegmentCount = GetSketchSegments(sketch2).Count;
                        if (candidateSegmentCount > 0)
                        {
                            latestSketchFeature = feature;
                            if (candidateSegmentCount == targetSegmentCount)
                            {
                                latestMatchingSketchFeature = feature;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Resolve active sketch feature failed: " + ex.Message);
            }
            Feature fallbackFeature = latestMatchingSketchFeature ?? latestSketchFeature;
            if (fallbackFeature != null)
            {
                Debug.WriteLine("[MAKE HOLE] Resolved in-context sketch by newest Part feature. name=" + SafeFeatureName(fallbackFeature) + ", targetSegments=" + targetSegmentCount);
            }
            return fallbackFeature;
        }

        private bool IsSameComObject(object first, object second)
        {
            if (first == null || second == null)
            {
                return false;
            }
            if (first == second)
            {
                return true;
            }
            IntPtr intPtr = IntPtr.Zero;
            IntPtr intPtr2 = IntPtr.Zero;
            try
            {
                intPtr = Marshal.GetIUnknownForObject(first);
                intPtr2 = Marshal.GetIUnknownForObject(second);
                return intPtr == intPtr2;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (intPtr != IntPtr.Zero)
                {
                    Marshal.Release(intPtr);
                }
                if (intPtr2 != IntPtr.Zero)
                {
                    Marshal.Release(intPtr2);
                }
            }
        }

        private Sketch FindSketchByName(ModelDoc2 model, string sketchName)
        {
            model = GetMakeHoleOwnerModel(model);
            if (model == null || string.IsNullOrWhiteSpace(sketchName))
            {
                return null;
            }
            try
            {
                for (Feature feature = model.FirstFeature() as Feature; feature != null; feature = feature.GetNextFeature() as Feature)
                {
                    if (string.Equals(SafeFeatureName(feature), sketchName, StringComparison.OrdinalIgnoreCase))
                    {
                        return feature.GetSpecificFeature2() as Sketch;
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        private Feature TryCreateSeedCurvePattern(ModelDoc2 model, Feature seedFeature, List<SketchSegment> segments, int count, MakeHoleOptions options)
        {
            if (model == null)
            {
                return null;
            }
            if (seedFeature == null)
            {
                Debug.WriteLine("[MAKE HOLE] Curve pattern skip. No seed feature selected.");
                return null;
            }
            trackedHoleFeatureName = SafeFeatureName(seedFeature);
            Debug.WriteLine("[MAKE HOLE] Track seed Hole Wizard feature=" + trackedHoleFeatureName);
            SketchSegment sketchSegment = FindLongestSketchSegment(segments);
            if (sketchSegment == null)
            {
                Debug.WriteLine("[MAKE HOLE] Curve pattern skip. No curve segment.");
                return null;
            }
            int patternCount = Math.Max(2, count);
            double num = Math.Max(0.001, options.PitchMm / 1000.0);
            try
            {
                model.ClearSelection2(All: true);
                bool flag = seedFeature.Select2(Append: false, 0);
                bool flag2 = SelectSketchSegment(sketchSegment, append: true);
                Debug.WriteLine("[MAKE HOLE] Curve pattern selection. seed=" + flag + ", curve=" + flag2 + ", count=" + patternCount + ", spacing=" + (num * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm");
                if (!flag || !flag2)
                {
                    return null;
                }
                Debug.WriteLine("[MAKE HOLE] Curve pattern definition path disabled. PatternFeatureArray setter causes SolidWorks AccessViolation.");
                bool commandOnlyInContext = pendingSplinePattern || model.GetType() == (int)swDocumentTypes_e.swDocASSEMBLY;
                Feature feature = null;
                if (!commandOnlyInContext)
                {
                    feature = TryCallLocalCurvePattern(model, seedFeature, sketchSegment, patternCount, num, 0, 0);
                    if (feature == null)
                    {
                        feature = TryCallLocalCurvePattern(model, seedFeature, sketchSegment, patternCount, num, 4, 1);
                    }
                }
                else
                {
                    Debug.WriteLine("[MAKE HOLE] Spline/Edit Component: use Curve Pattern PropertyManager so Equal Spacing can be enabled before automatic accept.");
                }
                if (feature == null)
                {
                    PreparePendingCurvePatternEquation(model);
                    if (TryOpenCurveDrivenPatternCommand(model, seedFeature, sketchSegment))
                    {
                        curvePatternCommandStarted = true;
                        StartPendingPatternEquationMonitor();
                        ResetPendingMakeHole(clearPatternEquation: false);
                        Debug.WriteLine("[MAKE HOLE] Curve pattern opened by RunCommand fallback.");
                    }
                }
                Debug.WriteLine("[MAKE HOLE] Curve pattern result. feature=" + ((feature == null) ? "null" : "ok"));
                if (feature != null)
                {
                    if (!TryRenamePendingPaintFeature(model, feature, isPattern: true))
                    {
                        feature.Name = "TAI_MAKE_HOLE_PATTERN";
                    }
                    TryApplyCurvePatternEquation(model, feature);
                }
                return feature;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Curve pattern failed: " + ex.Message);
                return null;
            }
        }

        private Feature TryCallLocalCurvePattern(ModelDoc2 model, Feature seedFeature, SketchSegment curveSegment, int patternCount, double spacing, int seedMark, int curveMark)
        {
            try
            {
                model.ClearSelection2(All: true);
                bool flag = SelectFeatureWithMark(seedFeature, append: false, seedMark);
                bool flag2 = SelectSketchSegmentWithMark(curveSegment, append: true, curveMark);
                Debug.WriteLine("[MAKE HOLE] Curve pattern call selection. seedMark=" + seedMark + ", curveMark=" + curveMark + ", seed=" + flag + ", curve=" + flag2);
                if (!flag || !flag2)
                {
                    return null;
                }
                Feature feature = model.FeatureManager.FeatureLocalCurveDrivenPattern(FlipDir1: false, patternCount, EqualSpacing1: true, spacing, 0, 0, 0, Direction2: false, FlipDir2: false, 1, EqualSpacing2: false, 0.0, PatternSeedOnly: false);
                Debug.WriteLine("[MAKE HOLE] Curve pattern call result. seedMark=" + seedMark + ", curveMark=" + curveMark + ", feature=" + ((feature == null) ? "null" : "ok"));
                return feature;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Curve pattern call failed. seedMark=" + seedMark + ", curveMark=" + curveMark + ", error=" + ex.Message);
                return null;
            }
        }

        private bool TryOpenCurveDrivenPatternCommand(ModelDoc2 model, Feature seedFeature, SketchSegment curveSegment)
        {
            if (model == null || seedFeature == null || curveSegment == null)
            {
                return false;
            }
            if (model.GetType() == (int)swDocumentTypes_e.swDocASSEMBLY)
            {
                try
                {
                    ModelDoc2 commandModel = GetMakeHoleOwnerModel(model);
                    if (commandModel == null || commandModel.GetType() != (int)swDocumentTypes_e.swDocPART)
                    {
                        return false;
                    }
                    commandModel.ClearSelection2(All: true);
                    bool seedSelected = SelectFeatureWithMark(seedFeature, append: false, 4);
                    bool curveSelected = SelectSketchSegmentWithMark(curveSegment, append: true, 1);
                    int seedCount = 0;
                    int curveCount = 0;
                    try
                    {
                        SelectionMgr selectionMgr = commandModel.SelectionManager as SelectionMgr;
                        seedCount = selectionMgr?.GetSelectedObjectCount2(4) ?? 0;
                        curveCount = selectionMgr?.GetSelectedObjectCount2(1) ?? 0;
                    }
                    catch
                    {
                    }
                    bool started = seedSelected && curveSelected && seedCount > 0 && curveCount > 0 && commandModel.Extension.RunCommand(362, "Curve Driven Pattern");
                    Debug.WriteLine("[MAKE HOLE] Edit Component Curve Pattern marked selection. seed=" + seedSelected + ", seedMark4=" + seedCount + ", curve=" + curveSelected + ", curveMark1=" + curveCount + ", started=" + started);
                    if (started)
                    {
                        TrySetCurvePatternUiByAutomation();
                    }
                    return started;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("[MAKE HOLE] Edit Component Curve Pattern marked selection failed: " + ex.Message);
                    return false;
                }
            }
            try
            {
                model.ClearSelection2(All: true);
                bool flag = SelectSketchSegmentWithMark(curveSegment, append: false, 0);
                bool flag2 = SelectFeatureWithMark(seedFeature, append: true, 0);
                bool flag3 = flag2 && flag && model.Extension.RunCommand(362, "Curve Driven Pattern");
                if (flag3)
                {
                    TrySetCurvePatternUiByAutomation();
                }
                Debug.WriteLine("[MAKE HOLE] Curve pattern RunCommand fallback curve-first. seed=" + flag2 + ", curve=" + flag + ", started=" + flag3);
                if (flag3)
                {
                    return true;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Curve pattern RunCommand curve-first failed: " + ex.Message);
            }
            try
            {
                model.ClearSelection2(All: true);
                bool flag4 = SelectFeatureWithMark(seedFeature, append: false, 4);
                bool flag5 = SelectSketchSegmentWithMark(curveSegment, append: true, 1);
                bool flag6 = flag4 && flag5 && model.Extension.RunCommand(362, "Curve Driven Pattern");
                if (flag6)
                {
                    TrySetCurvePatternUiByAutomation();
                }
                Debug.WriteLine("[MAKE HOLE] Curve pattern RunCommand fallback marked. seed=" + flag4 + ", curve=" + flag5 + ", started=" + flag6);
                return flag6;
            }
            catch (Exception ex2)
            {
                Debug.WriteLine("[MAKE HOLE] Curve pattern RunCommand fallback failed: " + ex2.Message);
                return false;
            }
        }

        private void PreparePendingCurvePatternEquation(ModelDoc2 model)
        {
            pendingPatternEquation = !string.IsNullOrWhiteSpace(pendingPatternLengthDimensionName) && pendingPatternMaxPitchMm > 1E-06;
            featureNamesBeforeCurvePattern = CollectFeatureNames(model);
            Debug.WriteLine("[MAKE HOLE] Pending pattern equation. enabled=" + pendingPatternEquation + ", lengthDim=" + pendingPatternLengthDimensionName + ", maxPitch=" + pendingPatternMaxPitchMm.ToString("0.###", CultureInfo.InvariantCulture) + "mm, featureCountBeforePattern=" + ((featureNamesBeforeCurvePattern != null) ? featureNamesBeforeCurvePattern.Count : 0));
        }

        private bool TryApplyPendingCurvePatternEquation(ModelDoc2 model)
        {
            Feature feature = FindNewCurvePatternFeature(model);
            if (feature == null)
            {
                Debug.WriteLine("[MAKE HOLE] Apply equation skip. New Curve Pattern not found.");
                return false;
            }
            TryRenamePendingPaintFeature(model, feature, isPattern: true);
            return TryApplyCurvePatternEquation(model, feature);
        }

        private void StartPendingPatternEquationMonitor()
        {
            StopPendingPatternEquationMonitor();
            if (pendingPatternEquation)
            {
                pendingPatternEquationPollCount = 0;
                pendingPatternEquationTimer = new System.Windows.Forms.Timer();
                pendingPatternEquationTimer.Interval = 500;
                pendingPatternEquationTimer.Tick += PendingPatternEquationTimer_Tick;
                pendingPatternEquationTimer.Start();
                Debug.WriteLine("[MAKE HOLE] Pattern equation monitor started.");
            }
        }

        private void PendingPatternEquationTimer_Tick(object sender, EventArgs e)
        {
            if (RunDeferredWork == null) RunPendingPatternEquationStep();
            else RunDeferredWork(RunPendingPatternEquationStep);
        }

        private void RunPendingPatternEquationStep()
        {
            pendingPatternEquationPollCount++;
            try
            {
                if (swApp?.ActiveDoc is ModelDoc2 model
                    && pendingPatternEquation
                    && !IsModelEditingFeature(model)
                    && !IsCurvePatternPropertyManagerVisible()
                    && TryApplyPendingCurvePatternEquation(model))
                {
                    Debug.WriteLine("[MAKE HOLE] Pattern equation monitor applied equation.");
                    StopPendingPatternEquationMonitor();
                    ResetPendingMakeHole();
                    return;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Pattern equation monitor failed: " + ex.Message);
            }
            if (pendingPatternEquationPollCount >= 120)
            {
                Debug.WriteLine("[MAKE HOLE] Pattern equation monitor timeout.");
                StopPendingPatternEquationMonitor();
            }
        }

        private bool IsModelEditingFeature(ModelDoc2 model)
        {
            if (model == null)
            {
                return false;
            }
            if (model.GetType() == (int)swDocumentTypes_e.swDocASSEMBLY)
            {
                // Trong Assembly, GetEditTarget la Part dang duoc Edit Component,
                // khong phai mot feature PropertyManager dang mo.
                return false;
            }
            return false;
        }

        private void StopPendingPatternEquationMonitor()
        {
            if (pendingPatternEquationTimer != null)
            {
                try
                {
                    pendingPatternEquationTimer.Stop();
                    pendingPatternEquationTimer.Tick -= PendingPatternEquationTimer_Tick;
                    pendingPatternEquationTimer.Dispose();
                }
                catch
                {
                }
                pendingPatternEquationTimer = null;
                pendingPatternEquationPollCount = 0;
            }
        }

        private void ClearPendingPaintRename()
        {
            StopPendingPaintRenameMonitor();
            pendingPaintRename = false;
            pendingPaintFeatureName = null;
            pendingHoleLabel = null;
            pendingHoleFamilyId = null;
        }

        private void StartPendingPaintRenameMonitor()
        {
            StopPendingPaintRenameMonitor();
            if (!pendingPaintRename || string.IsNullOrWhiteSpace(pendingPaintFeatureName))
            {
                return;
            }
            pendingPaintRenamePollCount = 0;
            pendingPaintRenameTimer = new System.Windows.Forms.Timer();
            pendingPaintRenameTimer.Interval = 500;
            pendingPaintRenameTimer.Tick += PendingPaintRenameTimer_Tick;
            pendingPaintRenameTimer.Start();
            Debug.WriteLine("[MAKE HOLE] Paint rename monitor started. name=" + pendingPaintFeatureName);
        }

        private void PendingPaintRenameTimer_Tick(object sender, EventArgs e)
        {
            if (RunDeferredWork == null) RunPendingPaintRenameStep();
            else RunDeferredWork(RunPendingPaintRenameStep);
        }

        private void RunPendingPaintRenameStep()
        {
            pendingPaintRenamePollCount++;
            try
            {
                if (swApp?.ActiveDoc is ModelDoc2 model && pendingPaintRename && !IsModelEditingFeature(model))
                {
                    Feature feature = FindNewHoleWizardFeature(model);
                    if (feature != null && TryRenamePendingPaintFeature(model, feature, isPattern: false))
                    {
                        Debug.WriteLine("[MAKE HOLE] Paint rename monitor renamed seed hole.");
                        StopPendingPaintRenameMonitor();
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Paint rename monitor failed: " + ex.Message);
            }
            if (pendingPaintRenamePollCount >= 120)
            {
                Debug.WriteLine("[MAKE HOLE] Paint rename monitor timeout.");
                StopPendingPaintRenameMonitor();
            }
        }

        private void StopPendingPaintRenameMonitor()
        {
            if (pendingPaintRenameTimer != null)
            {
                try
                {
                    pendingPaintRenameTimer.Stop();
                    pendingPaintRenameTimer.Tick -= PendingPaintRenameTimer_Tick;
                    pendingPaintRenameTimer.Dispose();
                }
                catch
                {
                }
                pendingPaintRenameTimer = null;
                pendingPaintRenamePollCount = 0;
            }
        }

        private bool TryRenamePendingPaintFeature(ModelDoc2 model, Feature feature, bool isPattern)
        {
            if (model == null || feature == null || !pendingPaintRename || string.IsNullOrWhiteSpace(pendingPaintFeatureName))
            {
                return false;
            }
            try
            {
                string baseName = pendingPaintFeatureName + (isPattern ? " PATTERN" : "");
                string oldName = SafeFeatureName(feature);
                if (!string.IsNullOrWhiteSpace(oldName) && oldName.StartsWith(baseName, StringComparison.OrdinalIgnoreCase))
                {
                    Debug.WriteLine("[MAKE HOLE] Paint rename skip; feature already named " + oldName);
                    return true;
                }
                string newName = MakeUniqueFeatureName(model, baseName);
                feature.Name = newName;
                if (!string.IsNullOrWhiteSpace(pendingHoleLabel))
                {
                    try
                    {
                        var geometry = ADDIN.HoleManagement.HoleGeometryAnalyzer.Analyze(feature,
                            ADDIN.HoleManagement.HoleFeatureClassifier.Classify(feature));
                        ADDIN.HoleManagement.HoleMetadataService.Initialize(swApp);
                        ADDIN.HoleManagement.HoleMetadataService.Write(model, feature,
                            new ADDIN.HoleManagement.HoleMetadata
                            {
                                FamilyId = pendingHoleFamilyId,
                                Label = pendingHoleLabel,
                                DiameterMm = geometry == null ? null : geometry.DiameterMm,
                                Role = isPattern ? "Pattern" : "Seed"
                            });
                    }
                    catch (Exception metadataError)
                    {
                        Debug.WriteLine("[MAKE HOLE] Metadata failed: " + metadataError.Message);
                    }
                }
                if (isPattern)
                {
                    trackedPatternFeatureName = newName;
                }
                else
                {
                    trackedHoleFeatureName = newName;
                }
                Debug.WriteLine("[MAKE HOLE] Paint rename. old=" + oldName + ", new=" + newName + ", pattern=" + isPattern);
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Paint rename failed: " + ex.Message);
                return false;
            }
        }

        private string BuildPaintFeatureName(MakeHoleOptions options)
        {
            if (options != null && !string.IsNullOrWhiteSpace(options.HoleLabel))
            {
                string size = options.DiameterMm > 0
                    ? "φ" + options.DiameterMm.ToString("0.###", CultureInfo.InvariantCulture) + " "
                    : "";
                return size + options.HoleLabel.Trim();
            }
            bool paint = options != null && options.Paint;
            string customName = NormalizePaintFeatureBaseText(options?.PaintNameText);
            if (!string.IsNullOrWhiteSpace(customName))
            {
                return paint ? customName + " " + "\u5857\u88C5" : customName;
            }
            if (!paint)
            {
                return null;
            }

            string sizeText = NormalizePaintHoleSizeText(options?.HoleSizeText);
            if (string.IsNullOrWhiteSpace(sizeText) && options != null && options.DiameterMm > 0.0)
            {
                sizeText = options.DiameterMm.ToString("0.###", CultureInfo.InvariantCulture);
            }
            if (string.IsNullOrWhiteSpace(sizeText))
            {
                sizeText = "HOLE";
            }
            return "\u03C6" + sizeText + " " + "\u5857\u88C5";
        }
        private string NormalizePaintFeatureBaseText(string text)
        {
            text = (text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(text))
            {
                return "";
            }
            string paintToken = "\u5857\u88C5";
            if (text.EndsWith(paintToken, StringComparison.OrdinalIgnoreCase))
            {
                text = text.Substring(0, text.Length - paintToken.Length).Trim();
            }
            text = text.Replace("×", "x").Replace("X", "x").Trim();
            if (string.IsNullOrWhiteSpace(text))
            {
                return "";
            }
            char first = text[0];
            if (char.IsDigit(first))
            {
                text = "\u03C6" + text;
            }
            return text;
        }

        private string NormalizePaintHoleSizeText(string text)
        {
            text = (text ?? "").Trim();
            if (text.StartsWith("φ", StringComparison.OrdinalIgnoreCase) || text.StartsWith("Φ", StringComparison.OrdinalIgnoreCase))
            {
                text = text.Substring(1);
            }
            text = text.Replace("×", "x").Replace("X", "x").Replace(" ", "");
            return text;
        }

        private string MakeUniqueFeatureName(ModelDoc2 model, string baseName)
        {
            baseName = string.IsNullOrWhiteSpace(baseName) ? "φHOLE 塗装" : baseName.Trim();
            if (FindFeatureByName(model, baseName) == null)
            {
                return baseName;
            }
            for (int i = 2; i < 1000; i++)
            {
                string name = baseName + "-" + i.ToString(CultureInfo.InvariantCulture);
                if (FindFeatureByName(model, name) == null)
                {
                    return name;
                }
            }
            return baseName + "-" + DateTime.Now.ToString("HHmmss", CultureInfo.InvariantCulture);
        }

        private Feature FindNewCurvePatternFeature(ModelDoc2 model)
        {
            model = GetMakeHoleOwnerModel(model);
            if (model == null)
            {
                return null;
            }
            Feature feature = null;
            try
            {
                for (Feature feature2 = model.FirstFeature() as Feature; feature2 != null; feature2 = feature2.GetNextFeature() as Feature)
                {
                    string text = SafeFeatureName(feature2);
                    string text2 = "";
                    try
                    {
                        text2 = feature2.GetTypeName2() ?? "";
                    }
                    catch
                    {
                    }
                    bool flag = featureNamesBeforeCurvePattern == null || string.IsNullOrEmpty(text) || !featureNamesBeforeCurvePattern.Contains(text);
                    bool flag2 = text2.IndexOf("Pattern", StringComparison.OrdinalIgnoreCase) >= 0 || text2.IndexOf("Curve", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Pattern", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｯ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｯ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｯ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｯ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｩ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｮ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｯ鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｷ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｯ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｯ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｮ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｫ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｴ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｮ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｣鬯ｮ・ｯ陷茨ｽｷ繝ｻ・ｽ繝ｻ・ｹ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｵ鬯ｯ・ｯ繝ｻ・ｮ郢晢ｽｻ繝ｻ・ｯ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｷ鬯ｮ・｣髮具ｽｻ繝ｻ・ｽ繝ｻ・ｨ鬮ｯ讓奇ｽｻ繧托ｽｽ・ｽ繝ｻ・ｲ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｱ鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｩ鬮ｯ譎｢・ｽ・ｷ郢晢ｽｻ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｮ繝ｻ・ｫ郢晢ｽｻ繝ｻ・ｴ鬯ｮ・ｮ隲幢ｽｶ繝ｻ・ｽ繝ｻ・｣驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｩ鬮ｯ譎｢・ｽ・ｷ郢晢ｽｻ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｮ繝ｻ・ｫ郢晢ｽｻ繝ｻ・ｴ鬯ｮ・ｮ隲幢ｽｶ繝ｻ・ｽ繝ｻ・｣驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｯ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｩ鬯ｮ・ｯ隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｷ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｯ繝ｻ・ｮ郢晢ｽｻ繝ｻ・ｫ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｴ鬯ｯ・ｮ繝ｻ・ｮ髫ｲ蟷｢・ｽ・ｶ郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｣鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｩ鬮ｯ譎｢・ｽ・ｷ郢晢ｽｻ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｮ繝ｻ・ｫ郢晢ｽｻ繝ｻ・ｴ鬯ｮ・ｮ隲幢ｽｶ繝ｻ・ｽ繝ｻ・｣驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｣鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｯ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｯ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｯ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｩ鬯ｯ・ｯ繝ｻ・ｮ郢晢ｽｻ繝ｻ・ｫ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｰ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｳ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｾ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｵ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｩ鬮ｯ譎｢・ｽ・ｷ郢晢ｽｻ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｮ繝ｻ・ｫ郢晢ｽｻ繝ｻ・ｴ鬯ｮ・ｮ隲幢ｽｶ繝ｻ・ｽ繝ｻ・｣驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｺ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｯ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｩ鬯ｮ・ｯ隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｷ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｯ繝ｻ・ｮ郢晢ｽｻ繝ｻ・ｫ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｴ鬯ｯ・ｮ繝ｻ・ｮ髫ｲ蟷｢・ｽ・ｶ郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｣鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｩ鬮ｯ譎｢・ｽ・ｷ郢晢ｽｻ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｮ繝ｻ・ｫ郢晢ｽｻ繝ｻ・ｴ鬯ｮ・ｮ隲幢ｽｶ繝ｻ・ｽ繝ｻ・｣驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｡鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｯ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｯ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｯ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｯ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｩ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｮ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｯ鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｷ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｯ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｯ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｮ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｫ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｴ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｯ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｮ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｮ鬯ｯ・ｮ繝ｻ・ｫ郢晢ｽｻ繝ｻ・ｲ鬮ｯ譎｢・ｽ・ｷ郢晢ｽｻ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｶ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｣鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｯ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｩ鬯ｮ・ｯ隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｷ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｯ繝ｻ・ｮ郢晢ｽｻ繝ｻ・ｫ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｴ鬯ｯ・ｮ繝ｻ・ｮ髫ｲ蟷｢・ｽ・ｶ郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｣鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｩ鬮ｯ譎｢・ｽ・ｷ郢晢ｽｻ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｮ繝ｻ・ｫ郢晢ｽｻ繝ｻ・ｴ鬯ｮ・ｮ隲幢ｽｶ繝ｻ・ｽ繝ｻ・｣驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｯ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｩ鬯ｮ・ｯ隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｷ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｯ繝ｻ・ｮ郢晢ｽｻ繝ｻ・ｫ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｴ鬯ｯ・ｮ繝ｻ・ｮ髫ｲ蟷｢・ｽ・ｶ郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｣鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｩ鬮ｯ譎｢・ｽ・ｷ郢晢ｽｻ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｮ繝ｻ・ｫ郢晢ｽｻ繝ｻ・ｴ鬯ｮ・ｮ隲幢ｽｶ繝ｻ・ｽ繝ｻ・｣驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｼ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｯ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｯ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｯ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｯ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｩ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｮ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｯ鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｷ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｯ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｯ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｮ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｫ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｴ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｯ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｮ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｮ鬯ｯ・ｮ繝ｻ・ｫ郢晢ｽｻ繝ｻ・ｲ鬮ｯ譎｢・ｽ・ｷ郢晢ｽｻ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｶ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｣鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｯ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｩ鬯ｮ・ｯ隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｷ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｯ繝ｻ・ｮ郢晢ｽｻ繝ｻ・ｫ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｴ鬯ｯ・ｮ繝ｻ・ｮ髫ｲ蟷｢・ｽ・ｶ郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｣鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｩ鬮ｯ譎｢・ｽ・ｷ郢晢ｽｻ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｮ繝ｻ・ｫ郢晢ｽｻ繝ｻ・ｴ鬯ｮ・ｮ隲幢ｽｶ繝ｻ・ｽ繝ｻ・｣驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｯ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｩ鬯ｮ・ｯ隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｷ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｯ繝ｻ・ｮ郢晢ｽｻ繝ｻ・ｫ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｴ鬯ｯ・ｮ繝ｻ・ｮ髫ｲ蟷｢・ｽ・ｶ郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｣鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｯ繝ｻ・ｯ郢晢ｽｻ繝ｻ・ｩ鬮ｯ譎｢・ｽ・ｷ郢晢ｽｻ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｯ・ｮ繝ｻ・ｫ郢晢ｽｻ繝ｻ・ｴ鬯ｮ・ｮ隲幢ｽｶ繝ｻ・ｽ繝ｻ・｣驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・｢鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｯ繝ｻ・ｩ髯晢ｽｷ繝ｻ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬯ｮ・ｫ繝ｻ・ｴ鬮ｮ諛ｶ・ｽ・｣郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・｢鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｯ・ｩ陝ｷ・｢繝ｻ・ｽ繝ｻ・｢鬮ｫ・ｴ髮懶ｽ｣繝ｻ・ｽ繝ｻ・｢驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｽ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｻ鬯ｩ蟷｢・ｽ・｢髫ｴ雜｣・ｽ・｢郢晢ｽｻ繝ｻ・ｽ郢晢ｽｻ繝ｻ・ｻ鬩幢ｽ｢隴趣ｽ｢繝ｻ・ｽ繝ｻ・ｻ驛｢譎｢・ｽ・ｻ郢晢ｽｻ繝ｻ・ｳ", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Curve Pattern", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (flag)
                    {
                        Debug.WriteLine("[MAKE HOLE] New pattern candidate. name=" + text + ", type=" + text2 + ", pattern=" + flag2);
                    }
                    if (flag && flag2)
                    {
                        feature = feature2;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] FindNewCurvePatternFeature failed: " + ex.Message);
            }
            Debug.WriteLine("[MAKE HOLE] FindNewCurvePatternFeature result=" + SafeFeatureName(feature));
            return feature;
        }

        private bool TryApplyCurvePatternEquation(ModelDoc2 model, Feature patternFeature)
        {
            if (model == null || patternFeature == null)
            {
                return false;
            }
            if (string.IsNullOrWhiteSpace(pendingPatternLengthDimensionName) || pendingPatternMaxPitchMm <= 1E-06)
            {
                Debug.WriteLine("[MAKE HOLE] Apply equation skip. Missing length dimension or pitch.");
                return false;
            }
            string text = GetPatternCountDimensionName(patternFeature);
            if (string.IsNullOrWhiteSpace(text))
            {
                text = "D1@" + SafeFeatureName(patternFeature);
                Debug.WriteLine("[MAKE HOLE] Pattern count dimension fallback=" + text);
            }
            string text2 = BuildPatternCountEquation(text, pendingPatternLengthDimensionName, pendingPatternMaxPitchMm);
            bool flag = AddOrUpdateEquation(model, text2);
            Debug.WriteLine("[MAKE HOLE] Apply pattern count equation. ok=" + flag + ", equation=" + text2);
            if (flag)
            {
                trackedPatternSketchName = pendingPatternSketchName;
                trackedPatternFeatureName = SafeFeatureName(patternFeature);
                trackedPatternCountDimensionName = text;
                trackedPatternLengthReference = pendingPatternLengthDimensionName;
                trackedPatternLengthReferenceIsExpression = pendingPatternLengthIsExpression;
                trackedPatternLengthMm = ((lastCalculatedPatternUsableLength > 1E-06)
                    ? (lastCalculatedPatternUsableLength * 1000.0)
                    : (pendingPatternSpacing * 1000.0 * Math.Max(1, pendingPatternCount - 1)));
                trackedPatternPitchMm = pendingPatternMaxPitchMm;
                Debug.WriteLine("[MAKE HOLE] Track pattern equation. patternFeature=" + trackedPatternFeatureName + ", countDim=" + trackedPatternCountDimensionName + ", lengthReference=" + trackedPatternLengthReference + ", expression=" + trackedPatternLengthReferenceIsExpression + ", holeFeature=" + trackedHoleFeatureName);
            }
            return flag;
        }

        private string GetPatternCountDimensionName(Feature patternFeature)
        {
            if (patternFeature == null)
            {
                return null;
            }
            try
            {
                Dimension dimension = patternFeature.Parameter("D1") as Dimension;
                string equationDimensionName = GetEquationDimensionName(dimension);
                if (!string.IsNullOrWhiteSpace(equationDimensionName))
                {
                    return equationDimensionName;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Get pattern D1 failed: " + ex.Message);
            }
            return null;
        }

        private string BuildPatternCountEquation(string patternDimensionName, string lengthDimensionName, double maxPitchMm)
        {
            return BuildPatternCountEquation(patternDimensionName, lengthDimensionName, maxPitchMm, pendingPatternLengthIsExpression);
        }

        private string BuildPatternCountEquation(string patternDimensionName, string lengthDimensionName, double maxPitchMm, bool lengthReferenceIsExpression)
        {
            string text = BuildPatternCountUiFormula(lengthDimensionName, maxPitchMm, lengthReferenceIsExpression).TrimStart('=');
            return "\"" + patternDimensionName + "\" = " + text;
        }

        private string BuildPatternCountUiFormula(string lengthDimensionName, double maxPitchMm)
        {
            return BuildPatternCountUiFormula(lengthDimensionName, maxPitchMm, pendingPatternLengthIsExpression);
        }

        private string BuildPatternCountUiFormula(string lengthDimensionName, double maxPitchMm, bool lengthReferenceIsExpression)
        {
            if (string.IsNullOrWhiteSpace(lengthDimensionName) || maxPitchMm <= 1E-06)
            {
                return "";
            }
            string text = Math.Round(maxPitchMm, 3, MidpointRounding.AwayFromZero).ToString("0.###", CultureInfo.InvariantCulture);
            string text2 = FormatPatternLengthReference(lengthDimensionName, lengthReferenceIsExpression);
            // Keep leading IIF((<len>/<pitch>... for TryParsePatternLengthReference compatibility.
            // Use INT instead of ROUND to avoid VBA banker's rounding at .5 and divide-by-zero when len < pitch/2.
            return "=IIF((" + text2 + "/" + text + ")<=1,2,IIF(((" + text2 + "/" + text + ")-INT(" + text2 + "/" + text + "))<=0.000001,INT(" + text2 + "/" + text + ")+1,INT(" + text2 + "/" + text + ")+2))";
        }

        private string BuildPatternSpacingEquation(string patternDimensionName, string lengthDimensionName, double maxPitchMm, bool lengthReferenceIsExpression)
        {
            string formula = BuildPatternSpacingUiFormula(lengthDimensionName, maxPitchMm, lengthReferenceIsExpression).TrimStart('=');
            return "\"" + patternDimensionName + "\" = " + formula;
        }

        private string BuildPatternSpacingUiFormula(string lengthDimensionName, double maxPitchMm, bool lengthReferenceIsExpression)
        {
            if (string.IsNullOrWhiteSpace(lengthDimensionName) || maxPitchMm <= 1E-06)
            {
                return "";
            }
            string pitch = Math.Round(maxPitchMm, 3, MidpointRounding.AwayFromZero).ToString("0.###", CultureInfo.InvariantCulture);
            string len = FormatPatternLengthReference(lengthDimensionName, lengthReferenceIsExpression);
            return "=IIF((" + len + "/" + pitch + ")-(int(" + len + "/" + pitch + "))=0," + pitch + "," + len + "/int((" + len + "/" + pitch + ")+1))";
        }

        private string FormatPatternLengthReference(string lengthReference)
        {
            return FormatPatternLengthReference(lengthReference, pendingPatternLengthIsExpression);
        }

        private string FormatPatternLengthReference(string lengthReference, bool lengthReferenceIsExpression)
        {
            if (string.IsNullOrWhiteSpace(lengthReference))
            {
                return "";
            }
            if (lengthReferenceIsExpression && double.TryParse(lengthReference, NumberStyles.Float, CultureInfo.InvariantCulture, out var result))
            {
                return result.ToString("0.###", CultureInfo.InvariantCulture);
            }
            return "\"" + lengthReference + "\"";
        }

        private bool AddOrUpdateEquation(ModelDoc2 model, string equation)
        {
            model = GetMakeHoleOwnerModel(model);
            if (model == null || string.IsNullOrWhiteSpace(equation))
            {
                return false;
            }
            try
            {
                IEquationMgr equationMgr = model.GetEquationMgr() as IEquationMgr;
                if (equationMgr == null)
                {
                    return false;
                }
                try
                {
                    if (!equationMgr.AutomaticRebuild) equationMgr.AutomaticRebuild = true;
                    if (!equationMgr.AutomaticSolveOrder) equationMgr.AutomaticSolveOrder = true;
                }
                catch
                {
                }
                string targetLeft = ExtractNormalizedEquationLeftSide(equation);
                int num = 0;
                try
                {
                    num = equationMgr.GetCount();
                }
                catch
                {
                }
                for (int i = 0; i < num; i++)
                {
                    string text = "";
                    try
                    {
                        text = Convert.ToString(equationMgr.Equation[i], CultureInfo.InvariantCulture);
                    }
                    catch
                    {
                    }
                    string existingLeft = ExtractNormalizedEquationLeftSide(text);
                    if (!string.IsNullOrWhiteSpace(existingLeft) && !string.IsNullOrWhiteSpace(targetLeft) &&
                        string.Equals(existingLeft, targetLeft, StringComparison.OrdinalIgnoreCase))
                    {
                        equationMgr.Equation[i] = equation;
                        TryRebuildEquations(equationMgr, model);
                        return true;
                    }
                }
                try
                {
                    equationMgr.Add2(-1, equation, true);
                }
                catch
                {
                    equationMgr.Add(-1, equation);
                }
                TryRebuildEquations(equationMgr, model);
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Add equation failed: " + ex.Message);
                return false;
            }
        }

        private bool DeleteEquationByLeftSide(ModelDoc2 model, string leftSide)
        {
            model = GetMakeHoleOwnerModel(model);
            if (model == null || string.IsNullOrWhiteSpace(leftSide))
            {
                return false;
            }
            try
            {
                IEquationMgr equationMgr = model.GetEquationMgr() as IEquationMgr;
                if (equationMgr == null)
                {
                    return false;
                }
                int num = 0;
                try
                {
                    num = equationMgr.GetCount();
                }
                catch
                {
                }
                for (int num2 = num - 1; num2 >= 0; num2--)
                {
                    string text = "";
                    try
                    {
                        text = Convert.ToString(equationMgr.Equation[num2], CultureInfo.InvariantCulture);
                    }
                    catch
                    {
                    }
                    if (!string.IsNullOrWhiteSpace(text) && text.TrimStart().StartsWith(leftSide.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            equationMgr.Delete(num2);
                        }
                        catch
                        {
                        }
                        TryRebuildEquations(equationMgr, model);
                        Debug.WriteLine("[MAKE HOLE] Deleted equation: " + text);
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Delete equation failed: " + ex.Message);
            }
            return false;
        }

        private bool DeleteEquationsContaining(ModelDoc2 model, string token)
        {
            model = GetMakeHoleOwnerModel(model);
            if (model == null || string.IsNullOrWhiteSpace(token))
            {
                return false;
            }
            bool flag = false;
            try
            {
                IEquationMgr equationMgr = model.GetEquationMgr() as IEquationMgr;
                if (equationMgr == null)
                {
                    return false;
                }
                int num = 0;
                try
                {
                    num = equationMgr.GetCount();
                }
                catch
                {
                }
                for (int num2 = num - 1; num2 >= 0; num2--)
                {
                    string text = "";
                    try
                    {
                        text = Convert.ToString(equationMgr.Equation[num2], CultureInfo.InvariantCulture);
                    }
                    catch
                    {
                    }
                    if (!string.IsNullOrWhiteSpace(text) && text.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        try
                        {
                            equationMgr.Delete(num2);
                        }
                        catch
                        {
                        }
                        flag = true;
                        Debug.WriteLine("[MAKE HOLE] Deleted related equation: " + text);
                    }
                }
                if (flag)
                {
                    TryRebuildEquations(equationMgr, model);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Delete related equations failed: " + ex.Message);
            }
            return flag;
        }

        private void TryRebuildEquations(IEquationMgr equationManager, ModelDoc2 model)
        {
            try
            {
                equationManager?.EvaluateAll();
            }
            catch
            {
            }
            try
            {
                model.EditRebuild3();
            }
            catch
            {
            }
        }

        private void LogCurvePatternManualValues()
        {
            Debug.WriteLine("[MAKE HOLE] Curve pattern UI auto input disabled to avoid SolidWorks crash.");
            Debug.WriteLine("[MAKE HOLE] Manual Curve Pattern values: Instance=" + Math.Max(2, pendingPatternCount).ToString(CultureInfo.InvariantCulture) + ", EqualSpacing=True, Spacing=" + (pendingPatternSpacing * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm, GeometryPattern=False.");
        }

        private void TrySetCurvePatternUiByAutomation()
        {
            try
            {
                Application.DoEvents();
                Thread.Sleep(1200);
                Application.DoEvents();
                int targetCount = Math.Max(2, pendingPatternCount);
                string text = targetCount.ToString(CultureInfo.InvariantCulture);
                AutomationElement rootElement = AutomationElement.RootElement;
                if (rootElement == null)
                {
                    LogCurvePatternManualValues();
                    return;
                }
                AutomationElement automationElement = FindSolidWorksAutomationWindow(rootElement);
                if (automationElement == null)
                {
                    Debug.WriteLine("[MAKE HOLE] UIA SolidWorks window not found.");
                    LogCurvePatternManualValues();
                    return;
                }
                List<AutomationElement> list = FindCurvePatternEditableControls(automationElement);
                Debug.WriteLine("[MAKE HOLE] UIA editable controls=" + list.Count);
                for (int i = 0; i < list.Count; i++)
                {
                    Debug.WriteLine("[MAKE HOLE] UIA edit #" + i + " value=" + GetAutomationValue(list[i]) + ", name=" + SafeAutomationText(list[i].Current.Name) + ", class=" + SafeAutomationText(list[i].Current.ClassName));
                }
                List<AutomationElement> controls = TakePropertyManagerControls(list);
                List<AutomationElement> list2 = FindLikelyCurvePatternCountControls(controls, targetCount);
                if (list2.Count == 0)
                {
                    Debug.WriteLine("[MAKE HOLE] UIA count control not found.");
                    LogCurvePatternManualValues();
                    return;
                }
                int num = list2.Any((AutomationElement item) => string.Equals(GetAutomationValue(item), text, StringComparison.OrdinalIgnoreCase)) ? 1 : 0;
                if (num == 0)
                {
                    foreach (AutomationElement item in list2.Take(2))
                    {
                        if (TrySetAutomationValue(item, text))
                        {
                            num++;
                            break;
                        }
                    }
                }
                if (num == 0)
                {
                    Debug.WriteLine("[MAKE HOLE] UIA set count failed.");
                    LogCurvePatternManualValues();
                    return;
                }
                bool spacingSet = TrySetCurvePatternSpacingControls(controls, pendingPatternSpacing * 1000.0);
                if (!spacingSet)
                {
                    Debug.WriteLine("[MAKE HOLE] UIA set spacing failed; keep Curve Pattern PropertyManager open.");
                    LogCurvePatternManualValues();
                    return;
                }
                TryEnableCurvePatternEqualSpacingOption();
                TryDisableCurvePatternGeometryOption();
                bool accepted = TryAcceptCurvePatternPropertyManager();
                Debug.WriteLine("[MAKE HOLE] UIA set Curve Pattern values. count=" + text + ", spacing=" + (pendingPatternSpacing * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm, accepted=" + accepted + ", equationAfterCreate=" + pendingPatternEquation + ", countControls=" + num);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] UIA set Curve Pattern count failed: " + ex.Message);
                LogCurvePatternManualValues();
            }
        }

        private bool IsEnabledAutomationElement(AutomationElement element)
        {
            try
            {
                return element != null && element.Current.IsEnabled && !element.Current.IsOffscreen;
            }
            catch
            {
                return false;
            }
        }

        private AutomationElement FindSolidWorksAutomationWindow(AutomationElement root)
        {
            try
            {
                AutomationElementCollection automationElementCollection = root.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window));
                foreach (AutomationElement item in automationElementCollection)
                {
                    string a = "";
                    try
                    {
                        Process processById = Process.GetProcessById(item.Current.ProcessId);
                        a = processById.ProcessName;
                    }
                    catch
                    {
                    }
                    if (string.Equals(a, "SLDWORKS", StringComparison.OrdinalIgnoreCase))
                    {
                        return item;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] UIA find SW window failed: " + ex.Message);
            }
            return null;
        }

        private List<AutomationElement> FindCurvePatternEditableControls(AutomationElement solidWorksWindow)
        {
            List<AutomationElement> list = new List<AutomationElement>();
            if (solidWorksWindow == null)
            {
                return list;
            }
            try
            {
                OrCondition condition = new OrCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit), new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Spinner), new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox));
                AutomationElementCollection automationElementCollection = solidWorksWindow.FindAll(TreeScope.Descendants, condition);
                foreach (AutomationElement item in automationElementCollection)
                {
                    list.Add(item);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] UIA find edit controls failed: " + ex.Message);
            }
            return list;
        }

        private List<AutomationElement> TakePropertyManagerControls(List<AutomationElement> controls)
        {
            List<AutomationElement> list = new List<AutomationElement>();
            if (controls == null)
            {
                return list;
            }
            foreach (AutomationElement control in controls)
            {
                string text = "";
                string a = "";
                try
                {
                    text = control.Current.ClassName ?? "";
                    a = control.Current.Name ?? "";
                }
                catch
                {
                }
                if (text.IndexOf("WindowsForms", StringComparison.OrdinalIgnoreCase) >= 0 || string.Equals(a, "Hole Type", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "Loose (AxB)", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "Circle (H)", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "Direction", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "Dim Edge X", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "Dim Left L", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "Dim Right R", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "Pitch @", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                list.Add(control);
            }
            Debug.WriteLine("[MAKE HOLE] UIA PM controls=" + list.Count);
            return list;
        }

        private List<AutomationElement> FindLikelyCurvePatternCountControls(List<AutomationElement> controls, int targetCount)
        {
            List<AutomationElement> list = new List<AutomationElement>();
            if (controls == null || controls.Count == 0)
            {
                return list;
            }
            List<AutomationElement> list2 = controls.Where((AutomationElement c) => IsSmallIntegerAutomationValue(GetAutomationValue(c))).ToList();
            if (list2.Count == 0)
            {
                return list;
            }
            List<AutomationElement> collection = list2.Where((AutomationElement c) => string.Equals(GetAutomationValue(c), targetCount.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)).ToList();
            list.AddRange(collection);
            if (list.Count > 0)
            {
                return list;
            }
            List<AutomationElement> collection2 = list2.Where((AutomationElement c) => string.Equals(GetAutomationValue(c), "6", StringComparison.OrdinalIgnoreCase)).ToList();
            list.AddRange(collection2);
            if (list.Count > 0)
            {
                return list;
            }
            string firstValue = GetAutomationValue(list2[0]);
            list.AddRange(list2.Where((AutomationElement c) => string.Equals(GetAutomationValue(c), firstValue, StringComparison.OrdinalIgnoreCase)));
            return list;
        }

        private bool IsSmallIntegerAutomationValue(string value)
        {
            int result;
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out result) && result >= 1 && result <= 999;
        }

        private string GetAutomationValue(AutomationElement element)
        {
            if (element == null)
            {
                return "";
            }
            try
            {
                if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var patternObject))
                {
                    return ((ValuePattern)patternObject).Current.Value ?? "";
                }
            }
            catch
            {
            }
            try
            {
                return element.Current.Name ?? "";
            }
            catch
            {
                return "";
            }
        }

        private bool TrySetAutomationValue(AutomationElement element, string value)
        {
            if (element == null)
            {
                return false;
            }
            try
            {
                if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var patternObject))
                {
                    ((ValuePattern)patternObject).SetValue(value);
                    return true;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] UIA ValuePattern set failed: " + ex.Message);
            }
            try
            {
                element.SetFocus();
                Application.DoEvents();
                SendKeys.SendWait("^a");
                SendKeys.SendWait(value);
                return true;
            }
            catch (Exception ex2)
            {
                Debug.WriteLine("[MAKE HOLE] UIA fallback SendKeys set failed: " + ex2.Message);
                return false;
            }
        }

        private string SafeAutomationText(string value)
        {
            return string.IsNullOrEmpty(value) ? "" : value.Replace(System.Environment.NewLine, " ");
        }

        private bool IsEqualSpacingAutomationName(string value)
        {
            string source = value ?? "";
            string text = source.Replace(" ", "");
            return source.IndexOf("Equal", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("EqualSpacing", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("\u7B49\u9593\u9694", StringComparison.Ordinal) >= 0;
        }

        private bool IsGeometryPatternAutomationName(string value)
        {
            string source = value ?? "";
            string text = source.Replace(" ", "");
            return source.IndexOf("Geometry", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("GeometryPattern", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("\u30B8\u30AA\u30E1\u30C8\u30EA", StringComparison.Ordinal) >= 0;
        }

        private bool IsCurvePatternPropertyManagerVisible()
        {
            try
            {
                AutomationElement rootElement = AutomationElement.RootElement;
                AutomationElement automationElement = rootElement == null ? null : FindSolidWorksAutomationWindow(rootElement);
                if (automationElement == null)
                {
                    return false;
                }
                AutomationElementCollection checkBoxes = automationElement.FindAll(
                    TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox));
                foreach (AutomationElement checkBox in checkBoxes)
                {
                    string name = "";
                    try
                    {
                        name = checkBox.Current.Name ?? "";
                    }
                    catch
                    {
                    }
                    if (IsEqualSpacingAutomationName(name))
                    {
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Curve Pattern PropertyManager visibility check failed: " + ex.Message);
            }
            return false;
        }

        private void TryEnableCurvePatternEqualSpacingOption()
        {
            try
            {
                Application.DoEvents();
                Thread.Sleep(300);
                Application.DoEvents();
                AutomationElement rootElement = AutomationElement.RootElement;
                if (rootElement == null)
                {
                    Debug.WriteLine("[MAKE HOLE] Enable Equal Spacing skip. UIA root null.");
                    return;
                }
                AutomationElement automationElement = FindSolidWorksAutomationWindow(rootElement);
                if (automationElement == null)
                {
                    Debug.WriteLine("[MAKE HOLE] Enable Equal Spacing skip. SW window not found.");
                    return;
                }
                AutomationElementCollection automationElementCollection = automationElement.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox));
                foreach (AutomationElement item in automationElementCollection)
                {
                    string text = "";
                    try
                    {
                        text = item.Current.Name ?? "";
                    }
                    catch
                    {
                        text = "";
                    }
                    Debug.WriteLine("[MAKE HOLE] Curve Pattern checkbox candidate. name=" + SafeAutomationText(text));
                    if (!IsEqualSpacingAutomationName(text))
                    {
                        continue;
                    }
                    object patternObject;
                    if (!item.TryGetCurrentPattern(TogglePattern.Pattern, out patternObject))
                    {
                        continue;
                    }
                    TogglePattern togglePattern = patternObject as TogglePattern;
                    if (togglePattern == null)
                    {
                        continue;
                    }
                    ToggleState toggleState = togglePattern.Current.ToggleState;
                    Debug.WriteLine("[MAKE HOLE] Equal Spacing checkbox found. name=" + text + ", state=" + toggleState);
                    if (toggleState != ToggleState.On)
                    {
                        togglePattern.Toggle();
                        Debug.WriteLine("[MAKE HOLE] Equal Spacing enabled.");
                    }
                    return;
                }
                Debug.WriteLine("[MAKE HOLE] Equal Spacing checkbox not found.");
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Enable Equal Spacing failed: " + ex.Message);
            }
        }

        private void TryDisableCurvePatternGeometryOption()
        {
            try
            {
                Application.DoEvents();
                Thread.Sleep(300);
                Application.DoEvents();
                AutomationElement rootElement = AutomationElement.RootElement;
                if (rootElement == null)
                {
                    Debug.WriteLine("[MAKE HOLE] Disable Geometry Pattern skip. UIA root null.");
                    return;
                }
                AutomationElement automationElement = FindSolidWorksAutomationWindow(rootElement);
                if (automationElement == null)
                {
                    Debug.WriteLine("[MAKE HOLE] Disable Geometry Pattern skip. SW window not found.");
                    return;
                }
                AutomationElementCollection automationElementCollection = automationElement.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox));
                foreach (AutomationElement item in automationElementCollection)
                {
                    string text = "";
                    try
                    {
                        text = item.Current.Name ?? "";
                    }
                    catch
                    {
                        text = "";
                    }
                    if (!IsGeometryPatternAutomationName(text))
                    {
                        continue;
                    }
                    object patternObject;
                    if (!item.TryGetCurrentPattern(TogglePattern.Pattern, out patternObject))
                    {
                        continue;
                    }
                    TogglePattern togglePattern = patternObject as TogglePattern;
                    if (togglePattern == null)
                    {
                        continue;
                    }
                    ToggleState toggleState = togglePattern.Current.ToggleState;
                    Debug.WriteLine("[MAKE HOLE] Geometry Pattern checkbox found. name=" + text + ", state=" + toggleState);
                    if (toggleState == ToggleState.On)
                    {
                        togglePattern.Toggle();
                        Debug.WriteLine("[MAKE HOLE] Geometry Pattern disabled.");
                    }
                    return;
                }
                Debug.WriteLine("[MAKE HOLE] Geometry Pattern checkbox not found.");
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Disable Geometry Pattern failed: " + ex.Message);
            }
        }

        private bool SelectFeatureWithMark(Feature feature, bool append, int mark)
        {
            if (feature == null)
            {
                return false;
            }
            try
            {
                return feature.Select2(append, mark);
            }
            catch
            {
                return false;
            }
        }

        private bool SelectSketchSegmentWithMark(SketchSegment segment, bool append, int mark)
        {
            if (segment == null)
            {
                return false;
            }
            SelectData selectData = null;
            try
            {
                selectData = ((((swApp?.ActiveDoc is ModelDoc2 modelDoc) ? modelDoc.SelectionManager : null) is SelectionMgr selectionMgr) ? selectionMgr.CreateSelectData() : null);
                if (selectData != null)
                {
                    selectData.Mark = mark;
                }
            }
            catch
            {
                selectData = null;
            }
            try
            {
                return segment.Select4(append, selectData);
            }
            catch
            {
                return false;
            }
        }

        private Feature TryCreateSeedCurvePatternDefinition(ModelDoc2 model, Feature seedFeature, SketchSegment curveSegment, int count, double spacing)
        {
            if (model == null || seedFeature == null || curveSegment == null)
            {
                return null;
            }
            ICurveDrivenPatternFeatureData data = null;
            try
            {
                object obj = model.FeatureManager.CreateDefinition(103);
                data = obj as ICurveDrivenPatternFeatureData;
                Debug.WriteLine("[MAKE HOLE] Curve pattern definition. data=" + ((data == null) ? "null" : "ok"));
                if (data == null)
                {
                    return null;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Curve pattern CreateDefinition failed: " + ex.Message);
                return null;
            }
            TrySetPatternValue("PatternFeatureArray", delegate
            {
                data.PatternFeatureArray = new object[1] { seedFeature };
            });
            TrySetPatternValue("D1Direction", delegate
            {
                data.D1Direction = curveSegment;
            });
            TrySetPatternValue("D1InstanceCount", delegate
            {
                data.D1InstanceCount = count;
            });
            TrySetPatternValue("D1IsEqualSpaced", delegate
            {
                data.D1IsEqualSpaced = true;
            });
            TrySetPatternValue("D1Spacing", delegate
            {
                data.D1Spacing = spacing;
            });
            TrySetPatternValue("D1ReverseDirection", delegate
            {
                data.D1ReverseDirection = false;
            });
            TrySetPatternValue("D1CurveMethod", delegate
            {
                data.D1CurveMethod = 0;
            });
            TrySetPatternValue("D1AlignmentMethod", delegate
            {
                data.D1AlignmentMethod = 0;
            });
            TrySetPatternValue("GeometryPattern", delegate
            {
                data.GeometryPattern = false;
            });
            TrySetPatternValue("VarySketch", delegate
            {
                data.VarySketch = false;
            });
            TrySetPatternValue("Dir2Specified", delegate
            {
                data.Dir2Specified = false;
            });
            TrySetPatternValue("D2PatternSeedOnly", delegate
            {
                data.D2PatternSeedOnly = false;
            });
            try
            {
                Feature feature = model.FeatureManager.CreateFeature(data);
                Debug.WriteLine("[MAKE HOLE] Curve pattern CreateFeature. feature=" + ((feature == null) ? "null" : "ok"));
                if (feature != null)
                {
                    feature.Name = "TAI_MAKE_HOLE_PATTERN_DEF";
                }
                return feature;
            }
            catch (Exception ex2)
            {
                Debug.WriteLine("[MAKE HOLE] Curve pattern CreateFeature failed: " + ex2.Message);
                return null;
            }
        }

        private void TrySetPatternValue(string name, Action setter)
        {
            try
            {
                setter();
                Debug.WriteLine("[MAKE HOLE] Curve pattern set " + name + " ok.");
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Curve pattern set " + name + " failed: " + ex.Message);
            }
        }

        private SketchSegment FindLongestSketchSegment(List<SketchSegment> segments)
        {
            if (segments == null || segments.Count == 0)
            {
                return null;
            }
            SketchSegment result = null;
            double num = 0.0;
            foreach (SketchSegment segment in segments)
            {
                double sketchSegmentApproxLength = GetSketchSegmentApproxLength(segment);
                if (sketchSegmentApproxLength > num)
                {
                    num = sketchSegmentApproxLength;
                    result = segment;
                }
            }
            Debug.WriteLine("[MAKE HOLE] Curve pattern segment. segments=" + segments.Count + ", length=" + (num * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm");
            return result;
        }

        private List<SketchSegment> GetUsableSketchSegments(Sketch sketch)
        {
            List<SketchSegment> list = new List<SketchSegment>();
            List<SketchSegment> sketchSegments = GetSketchSegments(sketch);
            foreach (SketchSegment item in sketchSegments)
            {
                double sketchSegmentApproxLength = GetSketchSegmentApproxLength(item);
                int num = -1;
                try
                {
                    num = item.GetType();
                }
                catch
                {
                }
                Debug.WriteLine("[MAKE HOLE] Pattern segment candidate. type=" + num + ", length=" + (sketchSegmentApproxLength * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm");
                if (sketchSegmentApproxLength > 1E-06)
                {
                    list.Add(item);
                }
            }
            return list;
        }

        private Sketch GetNewestSketchWithUsableSegments(ModelDoc2 model)
        {
            model = GetMakeHoleOwnerModel(model);
            if (model == null)
            {
                return null;
            }
            Sketch result = null;
            try
            {
                for (Feature feature = model.FirstFeature() as Feature; feature != null; feature = feature.GetNextFeature() as Feature)
                {
                    if (feature.GetSpecificFeature2() is Sketch sketch && GetUsableSketchSegments(sketch).Count > 0)
                    {
                        result = sketch;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] GetNewestSketchWithUsableSegments failed: " + ex.Message);
            }
            return result;
        }

        private double GetSketchSegmentApproxLength(SketchSegment segment)
        {
            if (segment == null)
            {
                return 0.0;
            }
            List<double[]> list = GetSketchSegmentPointsFallback(segment);
            if (list == null || list.Count < 2)
            {
                list = BuildSegmentSamplePoints(segment);
            }
            if (list == null || list.Count < 2)
            {
                return 0.0;
            }
            double num = 0.0;
            for (int i = 1; i < list.Count; i++)
            {
                num += Distance(list[i - 1], list[i]);
            }
            return num;
        }

        private List<double[]> BuildSegmentSamplePoints(SketchSegment segment)
        {
            List<double[]> list = new List<double[]>();
            try
            {
                if (segment.GetCurve() is Curve curve && TryGetCurveGeometry(curve, out var geometry))
                {
                    list.AddRange(SampleCurve(geometry, 32));
                }
            }
            catch
            {
            }
            return list;
        }

        private bool SelectSketchSegment(SketchSegment segment, bool append)
        {
            if (segment == null)
            {
                return false;
            }
            try
            {
                return segment.Select4(append, null);
            }
            catch
            {
                return false;
            }
        }

        private Feature TryCallHoleWizard5(ModelDoc2 model, int holeType, double diameter)
        {
            return TryCallHoleWizard5(model, holeType, diameter, 0.01, -1.0);
        }

        private Feature TryCallHoleWizard5(ModelDoc2 model, int genericHoleType, double diameter, double depth, double length)
        {
            if (model == null || diameter <= 1E-06)
            {
                return null;
            }
            double diameterMm = diameter * 1000.0;
            string sizeName = diameterMm.ToString("0.00", CultureInfo.InvariantCulture) + "mm";
            try
            {
                if (genericHoleType == 8 && length > 1E-06)
                {
                    string diagnosticMsg;
                    using (var schemeOverride = SlotSchemeOverride.TrySetOverallScheme(swApp, out diagnosticMsg))
                    {
                        if (schemeOverride == null)
                        {
                            Debug.WriteLine("[MAKE HOLE] " + diagnosticMsg);
                            return null;
                        }

                        Debug.WriteLine("[MAKE HOLE] " + diagnosticMsg);

                        Feature feature = model.FeatureManager.HoleWizard5(
                            genericHoleType,
                            (int)swWzdHoleStandards_e.swStandardAnsiMetric,
                            (int)swWzdHoleStandardFastenerTypes_e.swStandardAnsiMetricDrillSizes,
                            sizeName,
                            (short)swEndConditions_e.swEndCondBlind,
                            diameter,
                            depth,
                            length,
                            -1.0, -1.0, -1.0, -1.0, -1.0, -1.0,
                            -1.0, -1.0, -1.0, -1.0, -1.0, -1.0,
                            "",
                            RevDir: false,
                            FeatureScope: false,
                            AutoSelect: false,
                            AssemblyFeatureScope: false,
                            AutoSelectComponents: false,
                            PropagateFeatureToParts: false);
                        if (feature != null && length > diameter + 1E-06)
                        {
                            string schemeApplyMsg;
                            SlotSchemeOverride.TryEnsureSlotFeatureOverallScheme(swApp, model, feature, out schemeApplyMsg);
                            Debug.WriteLine("[MAKE HOLE] " + schemeApplyMsg);
                        }
                        return feature;
                    }
                }
                else
                {
                    return model.FeatureManager.HoleWizard5(
                        genericHoleType,
                        (int)swWzdHoleStandards_e.swStandardAnsiMetric,
                        (int)swWzdHoleStandardFastenerTypes_e.swStandardAnsiMetricDrillSizes,
                        sizeName,
                        (short)swEndConditions_e.swEndCondBlind,
                        diameter,
                        depth,
                        length,
                        -1.0, -1.0, -1.0, -1.0, -1.0, -1.0,
                        -1.0, -1.0, -1.0, -1.0, -1.0, -1.0,
                        "",
                        RevDir: false,
                        FeatureScope: false,
                        AutoSelect: false,
                        AssemblyFeatureScope: false,
                        AutoSelectComponents: false,
                        PropagateFeatureToParts: false);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] HoleWizard5 call failed. type=" + genericHoleType
                    + ", size=" + sizeName
                    + ", diameterMm=" + diameterMm.ToString("0.###", CultureInfo.InvariantCulture)
                    + ", depthMm=" + (depth * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                    + ", error=" + ex.Message);
                return null;
            }
        }

        private bool SelectSketchPoint(SketchPoint point, bool append)
        {
            if (point == null)
            {
                return false;
            }
            try
            {
                return point.Select4(append, null);
            }
            catch
            {
                return false;
            }
        }

        private SketchSegment FindNearestSketchSegment(List<SketchSegment> segments, double[] point)
        {
            if (segments == null || point == null)
            {
                return null;
            }
            SketchSegment sketchSegment = null;
            double num = double.MaxValue;
            foreach (SketchSegment segment in segments)
            {
                double segmentApproxDistance = GetSegmentApproxDistance(segment, point);
                if (segmentApproxDistance < num)
                {
                    num = segmentApproxDistance;
                    sketchSegment = segment;
                }
            }
            return sketchSegment ?? segments[0];
        }

        private double GetSegmentApproxDistance(SketchSegment segment, double[] point)
        {
            if (segment == null || point == null)
            {
                return double.MaxValue;
            }
            try
            {
                if (!(segment.GetCurve() is Curve curve) || !TryGetCurveGeometry(curve, out var geometry))
                {
                    return GetPointListApproxDistance(GetSketchSegmentPointsFallback(segment), point);
                }
                List<double[]> points = SampleCurve(geometry, 32);
                return GetPointListApproxDistance(points, point);
            }
            catch
            {
                return GetPointListApproxDistance(GetSketchSegmentPointsFallback(segment), point);
            }
        }

        private double GetPointListApproxDistance(List<double[]> points, double[] point)
        {
            if (points == null || points.Count == 0 || !IsPoint(point))
            {
                return double.MaxValue;
            }
            double num = double.MaxValue;
            foreach (double[] point2 in points)
            {
                if (IsPoint(point2))
                {
                    double num2 = Distance(point2, point);
                    if (num2 < num)
                    {
                        num = num2;
                    }
                }
            }
            return num;
        }

        private void CreateDivisionMarkerLines(ModelDoc2 model, Face2 face, List<double[]> pathPoints, List<double[]> divisionPoints, double markerLength)
        {
            if (model == null || pathPoints == null || pathPoints.Count < 2 || divisionPoints == null)
            {
                return;
            }
            foreach (double[] divisionPoint in divisionPoints)
            {
                if (!IsPoint(divisionPoint))
                {
                    continue;
                }
                int nearestPointIndex = GetNearestPointIndex(pathPoints, divisionPoint);
                double[] sampleTangent = GetSampleTangent(pathPoints, nearestPointIndex);
                if (sampleTangent == null || !TryGetFaceNormalAtPoint(face, divisionPoint, out var normal))
                {
                    model.SketchManager.CreatePoint(divisionPoint[0], divisionPoint[1], divisionPoint[2]);
                    continue;
                }
                double[] array = Normalize(Cross(normal, sampleTangent));
                if (array == null)
                {
                    model.SketchManager.CreatePoint(divisionPoint[0], divisionPoint[1], divisionPoint[2]);
                    continue;
                }
                double num = markerLength * 0.5;
                double[] array2 = Add(divisionPoint, Scale(array, 0.0 - num));
                double[] array3 = Add(divisionPoint, Scale(array, num));
                model.SketchManager.CreateLine(array2[0], array2[1], array2[2], array3[0], array3[1], array3[2]);
            }
        }

        private int GetNearestPointIndex(List<double[]> points, double[] target)
        {
            if (points == null || points.Count == 0 || !IsPoint(target))
            {
                return 0;
            }
            int result = 0;
            double num = double.MaxValue;
            for (int i = 0; i < points.Count; i++)
            {
                double num2 = Distance(points[i], target);
                if (num2 < num)
                {
                    num = num2;
                    result = i;
                }
            }
            return result;
        }

        private HolePoint[] BuildHolePoints(EdgeGeometry edge, double[] faceNormal, double[] sidePoint, MakeHoleOptions options)
        {
            double num = options.LeftOffsetMm / 1000.0;
            double num2 = options.RightOffsetMm / 1000.0;
            double num3 = options.PitchMm / 1000.0;
            double scale = options.EdgeOffsetMm / 1000.0;
            double num4 = edge.Length - num - num2;
            if (num4 <= 0.001)
            {
                return new HolePoint[0];
            }
            int num5 = Math.Max(2, (int)Math.Ceiling(num4 / num3) + 1);
            double num6 = ((num5 > 1) ? (num4 / (double)(num5 - 1)) : 0.0);
            double[] array = Normalize(Cross(faceNormal, edge.Direction));
            if (array == null)
            {
                return new HolePoint[0];
            }
            if (sidePoint != null)
            {
                double[] right = Scale(Add(edge.Start, edge.End), 0.5);
                double num7 = Dot(Subtract(sidePoint, right), array);
                if (num7 < 0.0)
                {
                    array = Scale(array, -1.0);
                }
            }
            HolePoint[] array2 = new HolePoint[num5];
            for (int i = 0; i < num5; i++)
            {
                double scale2 = num + num6 * (double)i;
                double[] left = Add(edge.Start, Scale(edge.Direction, scale2));
                double[] array3 = Add(left, Scale(array, scale));
                array2[i] = new HolePoint
                {
                    X = array3[0],
                    Y = array3[1],
                    Z = array3[2]
                };
            }
            return array2;
        }

        private HolePoint[] ToHolePoints(List<double[]> points)
        {
            if (points == null || points.Count == 0)
            {
                return new HolePoint[0];
            }
            List<HolePoint> list = new List<HolePoint>();
            foreach (double[] point in points)
            {
                if (!IsPoint(point))
                {
                    continue;
                }
                list.Add(new HolePoint
                {
                    X = point[0],
                    Y = point[1],
                    Z = point[2]
                });
            }
            return list.ToArray();
        }

        private Feature CreateCutHoles(ModelDoc2 model, Face2 face, double[] edgeDirection, double[] faceNormal, HolePoint[] points, MakeHoleOptions options)
        {
            model.ClearSelection2(All: true);
            if (!SelectFace(face, append: false))
            {
                return null;
            }
            LooseSize size = null;
            bool flag = string.Equals(options.HoleType, "Loose", StringComparison.OrdinalIgnoreCase);
            if (flag && !TryParseLooseSize(options.LooseType, out size))
            {
                MessageBox.Show("Loose AxB khong hop le. Hay nhap dang 10x16.", "Make Hole", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
                return null;
            }
            model.SketchManager.InsertSketch(UpdateEditRebuild: true);
            foreach (HolePoint holePoint in points)
            {
                if (flag)
                {
                    CreateLooseSlot(model, holePoint, edgeDirection, faceNormal, size, out _);
                }
                else
                {
                    model.SketchManager.CreateCircleByRadius(holePoint.X, holePoint.Y, holePoint.Z, options.DiameterMm / 2000.0);
                }
            }
            model.SketchManager.InsertSketch(UpdateEditRebuild: true);
            Feature feature = TryCutThroughAll(model);
            if (feature != null)
            {
                feature.Name = "Make Hole";
            }
            return feature;
        }

        private class RepairHoleSourceSelectionDialog : Form
        {
            private DataGridView grid;
            private Button btnRepair;
            private Button btnCancel;

            public List<RepairHoleBatchItem> SelectedRepairs { get; private set; } =
                new List<RepairHoleBatchItem>();

            public RepairHoleSourceSelectionDialog(
                List<RepairHoleGroup> groups,
                LooseSize looseSize,
                List<RepairHoleBatchItem> previousInput = null)
            {
                InitializeUI(groups, looseSize, previousInput);
            }

            private void InitializeUI(
                List<RepairHoleGroup> groups,
                LooseSize looseSize,
                List<RepairHoleBatchItem> previousInput)
            {
                Text = "Repair Hole";
                Size = new System.Drawing.Size(760, 435);
                MinimumSize = new System.Drawing.Size(760, 435);
                StartPosition = FormStartPosition.CenterScreen;
                FormBorderStyle = FormBorderStyle.FixedDialog;
                MaximizeBox = false;
                MinimizeBox = false;
                ShowInTaskbar = false;
                Font = new System.Drawing.Font("Segoe UI", 9.5f, System.Drawing.FontStyle.Regular);

                Label lblHeader = new Label
                {
                    Text = "Nhập kích thước Repair cho các nhóm lỗ méo:",
                    Location = new System.Drawing.Point(18, 14),
                    Size = new System.Drawing.Size(705, 24),
                    Font = new System.Drawing.Font("Segoe UI", 10.0f, System.Drawing.FontStyle.Bold)
                };
                Controls.Add(lblHeader);

                grid = new DataGridView
                {
                    Location = new System.Drawing.Point(18, 42),
                    Size = new System.Drawing.Size(710, 235),
                    AllowUserToAddRows = false,
                    AllowUserToDeleteRows = false,
                    AllowUserToResizeRows = false,
                    AllowUserToResizeColumns = true,
                    ReadOnly = false,
                    SelectionMode = DataGridViewSelectionMode.CellSelect,
                    MultiSelect = false,
                    RowHeadersVisible = false,
                    BackgroundColor = System.Drawing.SystemColors.Window,
                    BorderStyle = BorderStyle.Fixed3D,
                    EditMode = DataGridViewEditMode.EditOnEnter,
                    AutoGenerateColumns = false
                };

                grid.Columns.Add(new DataGridViewTextBoxColumn
                {
                    Name = "HoleType",
                    HeaderText = "Loại lỗ",
                    Width = 90,
                    ReadOnly = true
                });
                grid.Columns.Add(new DataGridViewTextBoxColumn
                {
                    Name = "CurrentSize",
                    HeaderText = "Kích thước hiện tại",
                    Width = 150,
                    ReadOnly = true
                });
                grid.Columns.Add(new DataGridViewTextBoxColumn
                {
                    Name = "Count",
                    HeaderText = "Số lượng",
                    Width = 75,
                    ReadOnly = true
                });
                grid.Columns.Add(new DataGridViewTextBoxColumn
                {
                    Name = "Recommend",
                    HeaderText = "RCM",
                    Width = 175,
                    ReadOnly = true
                });
                grid.Columns.Add(new DataGridViewTextBoxColumn
                {
                    Name = "RepairDia",
                    HeaderText = "Repair (Ø / WxL)",
                    AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
                    MinimumWidth = 130,
                    ReadOnly = false
                });

                grid.Columns["HoleType"].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
                grid.Columns["CurrentSize"].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
                grid.Columns["Count"].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
                grid.Columns["Recommend"].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
                grid.Columns["RepairDia"].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
                grid.Columns["RepairDia"].DefaultCellStyle.BackColor =
                    System.Drawing.Color.FromArgb(255, 255, 225);

                if (groups != null)
                {
                    foreach (RepairHoleGroup group in groups)
                    {
                        string prefillText = FindPreviousRepairInput(group, previousInput);
                        int rowIndex = grid.Rows.Add(
                            "Lỗ méo",
                            "Ø" + group.EquivalentDiameterMm.ToString("0.00", CultureInfo.InvariantCulture),
                            group.Count.ToString(CultureInfo.InvariantCulture),
                            group.RecommendedDisplayText,
                            prefillText);
                        grid.Rows[rowIndex].Tag = group;
                    }
                }

                Controls.Add(grid);

                Label lblNote = new Label
                {
                    Text = "RCM chỉ để tham khảo. Nhập 4.2 = lỗ tròn Ø4.2; nhập 5x25 = Slot 5x25; để trống = bỏ qua.",
                    Location = new System.Drawing.Point(18, 288),
                    Size = new System.Drawing.Size(705, 24),
                    ForeColor = System.Drawing.SystemColors.GrayText
                };
                Controls.Add(lblNote);

                btnRepair = new Button
                {
                    Text = "Repair",
                    Location = new System.Drawing.Point(506, 336),
                    Size = new System.Drawing.Size(105, 36),
                    UseVisualStyleBackColor = true
                };
                btnRepair.Click += BtnRepair_Click;
                Controls.Add(btnRepair);

                btnCancel = new Button
                {
                    Text = "Cancel",
                    Location = new System.Drawing.Point(623, 336),
                    Size = new System.Drawing.Size(105, 36),
                    DialogResult = DialogResult.Cancel,
                    CausesValidation = false,
                    UseVisualStyleBackColor = true
                };
                Controls.Add(btnCancel);

                AcceptButton = btnRepair;
                CancelButton = btnCancel;

                if (grid.Rows.Count > 0)
                {
                    grid.CurrentCell = grid.Rows[0].Cells["RepairDia"];
                }
            }

            private static string FindPreviousRepairInput(
                RepairHoleGroup group,
                List<RepairHoleBatchItem> previousInput)
            {
                if (group == null || previousInput == null || previousInput.Count == 0)
                {
                    return "";
                }

                double groupMin = Math.Min(group.WidthMm, group.HeightMm);
                double groupMax = Math.Max(group.WidthMm, group.HeightMm);
                RepairHoleBatchItem best = null;
                double bestScore = double.MaxValue;

                foreach (RepairHoleBatchItem item in previousInput)
                {
                    if (item == null)
                    {
                        continue;
                    }

                    double itemMin = Math.Min(item.SourceWidthMm, item.SourceHeightMm);
                    double itemMax = Math.Max(item.SourceWidthMm, item.SourceHeightMm);
                    double eqDiff = Math.Abs(group.EquivalentDiameterMm - item.SourceEquivalentDiameterMm);
                    double minDiff = Math.Abs(groupMin - itemMin);
                    double maxDiff = Math.Abs(groupMax - itemMax);

                    if (eqDiff > 0.06 || minDiff > 0.06 || maxDiff > 0.06)
                    {
                        continue;
                    }

                    double score = eqDiff + minDiff + maxDiff;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = item;
                    }
                }

                return best?.RepairInputText ?? "";
            }

            // Do not validate while leaving a cell. DataGridView CellValidating can
            // prevent Cancel/X from closing the dialog. All row values are validated
            // only when the user presses Repair.

            private void BtnRepair_Click(object sender, EventArgs e)
            {
                if (grid == null || grid.Rows.Count == 0)
                {
                    MessageBox.Show(
                        "Không có nhóm lỗ méo nào để Repair.",
                        "Repair Hole",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                    return;
                }

                try
                {
                    grid.EndEdit();
                }
                catch
                {
                }

                List<RepairHoleBatchItem> selected = new List<RepairHoleBatchItem>();
                List<string> emptyRows = new List<string>();

                foreach (DataGridViewRow row in grid.Rows)
                {
                    RepairHoleGroup group = row.Tag as RepairHoleGroup;
                    if (group == null)
                    {
                        continue;
                    }

                    string raw = Convert.ToString(
                        row.Cells["RepairDia"].Value,
                        CultureInfo.InvariantCulture)?.Trim();

                    if (string.IsNullOrWhiteSpace(raw))
                    {
                        emptyRows.Add(group.DisplayText);
                        continue;
                    }

                    if (!TryParseRepairTargetText(
                            raw,
                            out bool repairAsLoose,
                            out double repairDiameterMm,
                            out double slotWidthMm,
                            out double slotLengthMm,
                            out string normalizedTarget))
                    {
                        MessageBox.Show(
                            "Kích thước Repair không hợp lệ tại " + group.DisplayText
                            + ".\r\n\r\n"
                            + "Nhập 4.2 để tạo lỗ tròn Ø4.2, hoặc nhập 5x25 để tạo Slot 5x25.",
                            "Repair Hole",
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Warning);

                        grid.CurrentCell = row.Cells["RepairDia"];
                        grid.BeginEdit(true);
                        return;
                    }

                    selected.Add(new RepairHoleBatchItem
                    {
                        SourceEquivalentDiameterMm = group.EquivalentDiameterMm,
                        SourceWidthMm = group.WidthMm,
                        SourceHeightMm = group.HeightMm,
                        SourceCount = group.Count,
                        SourceDisplayText = group.DisplayText,
                        RepairAsLoose = repairAsLoose,
                        RepairDiameterMm = repairDiameterMm,
                        RepairSlotWidthMm = slotWidthMm,
                        RepairSlotLengthMm = slotLengthMm,
                        RepairInputText = normalizedTarget
                    });
                }

                if (emptyRows.Count > 0)
                {
                    DialogResult skipResult = MessageBox.Show(
                        "Có " + emptyRows.Count.ToString(CultureInfo.InvariantCulture)
                        + " nhóm lỗ chưa nhập "
                        + "Repair Size"
                        + ".\r\n\r\nBạn có muốn BỎ QUA các nhóm này và tiếp tục Repair các nhóm đã nhập không?",
                        "Repair Hole",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Question,
                        MessageBoxDefaultButton.Button2);

                    if (skipResult != DialogResult.Yes)
                    {
                        return;
                    }
                }

                if (selected.Count == 0)
                {
                    MessageBox.Show(
                        "Chưa có nhóm lỗ nào được nhập kích thước Repair.",
                        "Repair Hole",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                    return;
                }

                SelectedRepairs = selected;
                DialogResult = DialogResult.OK;
                Close();
            }

            private static bool TryParseRepairTargetText(
                string text,
                out bool repairAsLoose,
                out double repairDiameterMm,
                out double slotWidthMm,
                out double slotLengthMm,
                out string normalizedTarget)
            {
                repairAsLoose = false;
                repairDiameterMm = 0.0;
                slotWidthMm = 0.0;
                slotLengthMm = 0.0;
                normalizedTarget = "";

                string value = (text ?? "")
                    .Trim()
                    .ToLowerInvariant()
                    .Replace("mm", "")
                    .Replace(" ", "")
                    .Replace("×", "x")
                    .Replace("*", "x")
                    .Replace(",", ".");

                if (string.IsNullOrWhiteSpace(value))
                {
                    return false;
                }

                if (value.Contains("x"))
                {
                    string[] parts = value.Split(
                        new[] { 'x' },
                        StringSplitOptions.RemoveEmptyEntries);

                    if (parts.Length != 2
                        || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double a)
                        || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double b)
                        || a <= 1E-06
                        || b <= 1E-06)
                    {
                        return false;
                    }

                    slotWidthMm = Math.Min(a, b);
                    slotLengthMm = Math.Max(a, b);

                    // A straight slot must have an actual straight section.
                    if (slotLengthMm <= slotWidthMm + 1E-06)
                    {
                        return false;
                    }

                    repairAsLoose = true;
                    repairDiameterMm = slotWidthMm; // Hole Wizard slot width / diameter.
                    normalizedTarget = slotWidthMm.ToString("0.###", CultureInfo.InvariantCulture)
                        + "x"
                        + slotLengthMm.ToString("0.###", CultureInfo.InvariantCulture);
                    return true;
                }

                if (!double.TryParse(
                        value,
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out repairDiameterMm)
                    || repairDiameterMm <= 1E-06)
                {
                    return false;
                }

                normalizedTarget = repairDiameterMm.ToString("0.###", CultureInfo.InvariantCulture);
                return true;
            }
        }


        /// <summary>
        /// Parses a Repair target entered from the TaskPane.
        /// Plain number (for example 4.2) creates a circular Hole Wizard target.
        /// AxB (for example 5x25) creates a slot/Loose target.
        /// </summary>
        public static bool TryParseRepairTargetText(
            string text,
            out bool repairAsLoose,
            out double repairDiameterMm,
            out double slotWidthMm,
            out double slotLengthMm,
            out string normalizedTarget)
        {
            repairAsLoose = false;
            repairDiameterMm = 0.0;
            slotWidthMm = 0.0;
            slotLengthMm = 0.0;
            normalizedTarget = "";

            string value = (text ?? "")
                .Trim()
                .ToLowerInvariant()
                .Replace("mm", "")
                .Replace(" ", "")
                .Replace("×", "x")
                .Replace("*", "x")
                .Replace(",", ".");

            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            if (value.Contains("x"))
            {
                string[] parts = value.Split(
                    new[] { 'x' },
                    StringSplitOptions.RemoveEmptyEntries);

                if (parts.Length != 2
                    || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double a)
                    || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double b)
                    || a <= 1E-06
                    || b <= 1E-06)
                {
                    return false;
                }

                slotWidthMm = Math.Min(a, b);
                slotLengthMm = Math.Max(a, b);

                if (slotLengthMm <= slotWidthMm + 1E-06)
                {
                    return false;
                }

                repairAsLoose = true;
                repairDiameterMm = slotWidthMm;
                normalizedTarget = slotWidthMm.ToString("0.###", CultureInfo.InvariantCulture)
                    + "x"
                    + slotLengthMm.ToString("0.###", CultureInfo.InvariantCulture);
                return true;
            }

            if (!double.TryParse(
                    value,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out repairDiameterMm)
                || repairDiameterMm <= 1E-06)
            {
                return false;
            }

            normalizedTarget = repairDiameterMm.ToString("0.###", CultureInfo.InvariantCulture);
            return true;
        }

        private bool TryGetExactCircularRepairLoopDiameter(
            List<Edge> edges,
            double width,
            double height,
            out double diameterM)
        {
            diameterM = 0.0;

            if (edges == null || edges.Count == 0)
            {
                return false;
            }

            // IMPORTANT:
            // Do NOT use sampled Width/Height to decide whether a loop is a true
            // circle. SampleCurve/SampleRepairEdge can produce a distorted bounding
            // box for a perfectly circular SolidWorks edge (for example 4.191 x
            // 3.561 mm for a real Ø4.2 hole). That caused valid round holes to be
            // misclassified as "Lỗ méo".
            //
            // A closed Face Loop whose ALL edges are circular and share the same
            // center + radius is geometrically a true circle. Such holes are already
            // valid and must never enter Repair Hole.
            double[] referenceCenter = null;
            double referenceRadius = 0.0;

            foreach (Edge edge in edges)
            {
                if (edge == null
                    || !TryGetCircularEdgeData(
                        edge,
                        out double[] center,
                        out double radius)
                    || !IsPoint(center)
                    || radius <= 1E-06)
                {
                    return false;
                }

                if (referenceCenter == null)
                {
                    referenceCenter = center;
                    referenceRadius = radius;
                    continue;
                }

                // 0.02 mm is only numerical COM/geometry tolerance.
                // It is NOT a Repair-size tolerance.
                if (Distance(referenceCenter, center) > 0.00002
                    || Math.Abs(referenceRadius - radius) > 0.00002)
                {
                    return false;
                }
            }

            if (referenceCenter == null || referenceRadius <= 1E-06)
            {
                return false;
            }

            diameterM = referenceRadius * 2.0;

            Debug.WriteLine(
                "[REPAIR HOLE SCAN] exact circular loop detected from curve geometry."
                + " dia="
                + (diameterM * 1000.0).ToString(
                    "0.###",
                    CultureInfo.InvariantCulture)
                + "mm"
                + ((width > 1E-09 && height > 1E-09)
                    ? ", sampledBBox="
                        + (width * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                        + " x "
                        + (height * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                        + "mm"
                    : ", analytic-fast"));

            return true;
        }

        private bool TryResolveRepairCandidateFamily(
            ModelDoc2 model,
            Face2 sourceFace,
            RepairHoleLoopCandidate candidate)
        {
            if (model == null || sourceFace == null || candidate == null || candidate.Edges == null)
            {
                return false;
            }

            Dictionary<string, int> nameScores =
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string> nameTypes =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, Feature> nameFeatures =
                new Dictionary<string, Feature>(StringComparer.OrdinalIgnoreCase);

            foreach (Edge edge in candidate.Edges)
            {
                if (edge == null)
                {
                    continue;
                }

                Array adjacent = null;
                try
                {
                    adjacent = edge.GetTwoAdjacentFaces2() as Array;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine(
                        "[RH FAMILY] GetTwoAdjacentFaces2 failed. loop="
                        + candidate.Index.ToString(CultureInfo.InvariantCulture)
                        + ", error="
                        + ex.Message);
                }

                if (adjacent == null)
                {
                    continue;
                }

                foreach (object obj in adjacent)
                {
                    if (!(obj is Face2 adjacentFace))
                    {
                        continue;
                    }

                    if (AreSameEntities(adjacentFace, sourceFace))
                    {
                        continue;
                    }

                    Feature feature = null;
                    try
                    {
                        feature = adjacentFace.GetFeature() as Feature;
                    }
                    catch
                    {
                    }

                    if (feature == null)
                    {
                        continue;
                    }

                    string featureName = SafeFeatureName(feature);
                    string featureType = "";
                    try
                    {
                        featureType = feature.GetTypeName2() ?? "";
                    }
                    catch
                    {
                    }

                    if (string.IsNullOrWhiteSpace(featureName)
                        || string.Equals(featureType, "FlatPattern", StringComparison.OrdinalIgnoreCase)
                        || featureName.IndexOf("RH-F", StringComparison.OrdinalIgnoreCase) >= 0
                        || featureName.IndexOf("RH-P", StringComparison.OrdinalIgnoreCase) >= 0
                        || featureName.IndexOf("RH-DelSurf", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        continue;
                    }

                    if (!nameScores.ContainsKey(featureName))
                    {
                        nameScores[featureName] = 0;
                    }

                    nameScores[featureName]++;
                    nameTypes[featureName] = featureType;
                    nameFeatures[featureName] = feature;
                }
            }

            if (nameScores.Count == 0)
            {
                Debug.WriteLine(
                    "[RH FAMILY] loop="
                    + candidate.Index.ToString(CultureInfo.InvariantCulture)
                    + " source feature not resolved; keep geometry-only grouping.");
                return false;
            }

            string selectedName = nameScores.Keys
                .OrderByDescending(name =>
                    nameScores[name] * 1000
                    + GetRepairFeatureTypePriority(
                        nameTypes.ContainsKey(name) ? nameTypes[name] : ""))
                .ThenBy(name => name, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

            Feature selectedFeature = selectedName != null && nameFeatures.ContainsKey(selectedName)
                ? nameFeatures[selectedName]
                : null;
            string selectedType = selectedName != null && nameTypes.ContainsKey(selectedName)
                ? nameTypes[selectedName]
                : "";

            if (selectedFeature == null)
            {
                return false;
            }

            candidate.SourceFeatureName = selectedName;
            candidate.SourceFeatureType = selectedType;

            string cacheKey = selectedType + "|" + selectedName;
            if (repairFamilyResolutionCache.TryGetValue(
                    cacheKey,
                    out RepairFamilyResolutionCacheEntry cachedFamily)
                && cachedFamily != null
                && !string.IsNullOrWhiteSpace(cachedFamily.SeedName)
                && cachedFamily.FamilyDiameterM > 1E-09)
            {
                candidate.FamilyDiameterM = cachedFamily.FamilyDiameterM;
                candidate.FamilyDisplayName = cachedFamily.SeedName;
                candidate.FamilyKey = "SEED|"
                    + cachedFamily.SeedName
                    + "|"
                    + (cachedFamily.FamilyDiameterM * 1000.0)
                        .ToString("0.###", CultureInfo.InvariantCulture);
                candidate.IsSlotFamily = cachedFamily.IsSlotFamily;
                candidate.SeedSlotWidthM = cachedFamily.SlotWidthM;
                candidate.SeedSlotLengthM = cachedFamily.SlotLengthM;

                Debug.WriteLine(
                    "[RH FAMILY CACHE] hit. feature="
                    + selectedName
                    + ", seed="
                    + cachedFamily.SeedName);
                return true;
            }

            string seedName = "";
            double familyDiameterM = 0.0;
            bool seedIsSlot = false;
            double seedSlotWidthM = 0.0;
            double seedSlotLengthM = 0.0;
            Feature resolvedSeedFeature = null;
            bool isPattern = selectedType.IndexOf("Pattern", StringComparison.OrdinalIgnoreCase) >= 0;

            if (isPattern)
            {
                if (TryGetRepairPatternSeedHoleInfo(
                        model,
                        selectedFeature,
                        candidate.EquivalentDiameterM,
                        out Feature seedFeature,
                        out double seedDiameterM,
                        out int _))
                {
                    resolvedSeedFeature = seedFeature;
                    seedName = SafeFeatureName(seedFeature);
                    familyDiameterM = seedDiameterM;
                }
            }
            else if (selectedType.IndexOf("HoleWzd", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                if (TryGetRepairHoleWizardDiameter(
                        model,
                        selectedFeature,
                        candidate.EquivalentDiameterM,
                        out double directDiameterM))
                {
                    resolvedSeedFeature = selectedFeature;
                    seedName = selectedName;
                    familyDiameterM = directDiameterM;
                }
            }

            if (resolvedSeedFeature != null
                && TryGetRepairHoleWizardSlotSize(
                    model,
                    resolvedSeedFeature,
                    out double slotWidthM,
                    out double slotLengthM))
            {
                seedIsSlot = true;
                seedSlotWidthM = slotWidthM;
                seedSlotLengthM = slotLengthM;
                // For a slot, the family width is the Hole Wizard diameter.
                familyDiameterM = slotWidthM;
            }

            if (!string.IsNullOrWhiteSpace(seedName) && familyDiameterM > 1E-09)
            {
                // Same physical seed must map to the same family whether the
                // loop belongs to the seed HoleWzd itself or to its CurvePattern.
                string diaKey = (familyDiameterM * 1000.0)
                    .ToString("0.###", CultureInfo.InvariantCulture);
                candidate.FamilyKey = "SEED|" + seedName + "|" + diaKey;
                candidate.FamilyDisplayName = seedName;
                candidate.FamilyDiameterM = familyDiameterM;
                candidate.IsSlotFamily = seedIsSlot;
                candidate.SeedSlotWidthM = seedSlotWidthM;
                candidate.SeedSlotLengthM = seedSlotLengthM;

                repairFamilyResolutionCache[cacheKey] =
                    new RepairFamilyResolutionCacheEntry
                    {
                        SeedName = seedName,
                        FamilyDiameterM = familyDiameterM,
                        IsSlotFamily = seedIsSlot,
                        SlotWidthM = seedSlotWidthM,
                        SlotLengthM = seedSlotLengthM
                    };

                Debug.WriteLine(
                    "[RH FAMILY] loop="
                    + candidate.Index.ToString(CultureInfo.InvariantCulture)
                    + ", exact="
                    + candidate.IsExactCircle
                    + ", source="
                    + selectedName
                    + " ("
                    + selectedType
                    + ")"
                    + ", seed="
                    + seedName
                    + ", familyDia="
                    + (familyDiameterM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                    + "mm");
                return true;
            }

            // Non-Hole-Wizard fallback.  Keep the owner feature in the key so
            // unrelated loops of the same measured size are never merged.
            if (!string.IsNullOrWhiteSpace(selectedName))
            {
                double fallbackDiameterM = candidate.EquivalentDiameterM;
                string diaKey = (fallbackDiameterM * 1000.0)
                    .ToString("0.###", CultureInfo.InvariantCulture);
                candidate.FamilyKey = "FEATURE|" + selectedName + "|" + diaKey;
                candidate.FamilyDisplayName = selectedName;
                candidate.FamilyDiameterM = fallbackDiameterM;

                Debug.WriteLine(
                    "[RH FAMILY] loop="
                    + candidate.Index.ToString(CultureInfo.InvariantCulture)
                    + ", exact="
                    + candidate.IsExactCircle
                    + ", fallbackFeature="
                    + selectedName
                    + ", familyDia="
                    + diaKey
                    + "mm");
                return true;
            }

            return false;
        }

        private List<RepairHoleLoopCandidate> ScanRepairHoleLoops(
            Face2 face,
            out string message)
        {
            message = "";
            List<RepairHoleLoopCandidate> candidates = new List<RepairHoleLoopCandidate>();
            repairFamilyResolutionCache.Clear();
            repairHoleWizardSeedInfoCache.Clear();
            if (face == null)
            {
                message = "Khong co mat de scan.";
                return candidates;
            }

            Array loopArray = null;
            try
            {
                loopArray = face.GetLoops() as Array;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE SCAN] GetLoops failed: " + ex.Message);
            }

            if (loopArray == null)
            {
                message = "Khong lay duoc danh sach loop tren mat da chon.";
                return candidates;
            }

            ModelDoc2 model = swApp?.ActiveDoc as ModelDoc2;
            FacePlaneFrame facePlaneFrame = CreateFacePlaneFrame(face);
            int loopIndex = 0;
            int exactCount = 0;
            int malformedCount = 0;

            foreach (object itemObj in loopArray)
            {
                if (!(itemObj is Loop loop))
                {
                    continue;
                }

                loopIndex++;
                bool isOuter = false;
                try
                {
                    isOuter = loop.IsOuter();
                }
                catch
                {
                }

                if (isOuter)
                {
                    continue;
                }

                List<double[]> sampledPoints = new List<double[]>();
                List<double[]> circularCenters = new List<double[]>();
                List<Edge> edges = new List<Edge>();

                Array edgeArray = null;
                try
                {
                    edgeArray = loop.GetEdges() as Array;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("[REPAIR HOLE SCAN] loop " + loopIndex + " GetEdges failed: " + ex.Message);
                }

                if (edgeArray != null)
                {
                    foreach (object edgeObj in edgeArray)
                    {
                        if (edgeObj is Edge edge)
                        {
                            edges.Add(edge);
                            if (TryGetCircularEdgeData(edge, out var cCenter, out var _))
                            {
                                circularCenters.Add(cCenter);
                            }
                        }
                    }
                }

                // V19 fast path: classify analytic circles BEFORE sampling.
                // Exact circles do not need 32/65 sampled points; their center and
                // radius are already known exactly from the curve geometry.
                bool isExactCircle = TryGetExactCircularRepairLoopDiameter(
                    edges,
                    0.0,
                    0.0,
                    out double exactCircleDiameterM);

                double[] center = null;
                double width = 0.0;
                double height = 0.0;

                if (isExactCircle && circularCenters.Count > 0)
                {
                    center = circularCenters[0];
                    width = exactCircleDiameterM;
                    height = exactCircleDiameterM;
                }
                else
                {
                    foreach (Edge edge in edges)
                    {
                        if (TryGetEdgeGeometry(edge, out var geometry))
                        {
                            sampledPoints.AddRange(SampleCurve(geometry, 12));
                        }
                        else
                        {
                            sampledPoints.AddRange(SampleRepairEdge(edge, 20));
                        }
                    }

                    if (!TryGetLoopCenter(
                            sampledPoints,
                            circularCenters,
                            facePlaneFrame,
                            out center,
                            out width,
                            out height))
                    {
                        Debug.WriteLine("[REPAIR HOLE SCAN] loop " + loopIndex + " skipped: no center");
                        continue;
                    }
                }

                double perimeterM;
                double equivalentDiameterM;
                double storedWidth = width;
                double storedHeight = height;

                if (isExactCircle)
                {
                    exactCount++;
                    equivalentDiameterM = exactCircleDiameterM;
                    perimeterM = Math.PI * exactCircleDiameterM;
                    // Width/height from a 3D sampled BBox can look elliptical in
                    // FlatPattern coordinates.  For an exact circle, its analytic
                    // diameter is authoritative.
                    storedWidth = exactCircleDiameterM;
                    storedHeight = exactCircleDiameterM;
                }
                else
                {
                    malformedCount++;
                    perimeterM = GetRepairLoopPerimeter(edges);
                    if (perimeterM <= 1E-06)
                    {
                        Debug.WriteLine("[REPAIR HOLE SCAN] loop #" + loopIndex + " skipped: invalid perimeter.");
                        continue;
                    }

                    equivalentDiameterM = perimeterM / Math.PI;
                }

                double[] majorDirection = GetRepairLoopMajorDirection(
                    sampledPoints,
                    facePlaneFrame,
                    storedWidth,
                    storedHeight) ?? facePlaneFrame?.AxisU;

                RepairHoleLoopCandidate candidate = new RepairHoleLoopCandidate
                {
                    Index = loopIndex,
                    Edges = edges,
                    SampledPoints = sampledPoints
                        .Where(p => IsPoint(p))
                        .Select(p => new double[3] { p[0], p[1], p[2] })
                        .ToList(),
                    FallbackCenter = center,
                    Width = storedWidth,
                    Height = storedHeight,
                    PerimeterM = perimeterM,
                    EquivalentDiameterM = equivalentDiameterM,
                    MajorDirection = majorDirection,
                    IsExactCircle = isExactCircle,
                    ExactCircleDiameterM = isExactCircle ? exactCircleDiameterM : 0.0
                };

                if (model != null)
                {
                    TryResolveRepairCandidateFamily(model, face, candidate);
                }

                candidates.Add(candidate);

                if (isExactCircle)
                {
                    Debug.WriteLine(
                        "[REPAIR HOLE SCAN] loop #"
                        + loopIndex
                        + " EXACT FAMILY MEMBER Ø"
                        + (exactCircleDiameterM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                        + "mm, family="
                        + (string.IsNullOrWhiteSpace(candidate.FamilyDisplayName)
                            ? "<unresolved>"
                            : candidate.FamilyDisplayName));
                }
                else
                {
                    Debug.WriteLine("[REPAIR HOLE SCAN] loop #" + loopIndex
                        + " DEFORMED"
                        + ": W=" + (width * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm"
                        + ", H=" + (height * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm"
                        + ", perim=" + (perimeterM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm"
                        + ", eqDia=" + (equivalentDiameterM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm"
                        + ", family="
                        + (string.IsNullOrWhiteSpace(candidate.FamilyDisplayName)
                            ? "<unresolved>"
                            : candidate.FamilyDisplayName)
                        + ", center=(" + (center[0] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + ","
                        + (center[1] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + ","
                        + (center[2] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + ")");
                }
            }

            Debug.WriteLine(
                "[REPAIR HOLE SCAN] inner family members="
                + candidates.Count.ToString(CultureInfo.InvariantCulture)
                + ", malformed="
                + malformedCount.ToString(CultureInfo.InvariantCulture)
                + ", exact="
                + exactCount.ToString(CultureInfo.InvariantCulture));
            return candidates;
        }

        private bool AreRepairCandidatesSameFamily(
            RepairHoleLoopCandidate first,
            RepairHoleLoopCandidate second)
        {
            if (first == null || second == null)
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(first.FamilyKey)
                && !string.IsNullOrWhiteSpace(second.FamilyKey))
            {
                return string.Equals(
                    first.FamilyKey,
                    second.FamilyKey,
                    StringComparison.OrdinalIgnoreCase);
            }

            // Fail-safe fallback: only malformed candidates use legacy geometry
            // grouping when a source family could not be resolved.  Exact circles
            // are never pulled into an unresolved family by diameter alone.
            if (first.IsExactCircle || second.IsExactCircle)
            {
                return false;
            }

            double firstMinMm = Math.Min(first.MeasuredWidthMm, first.MeasuredHeightMm);
            double firstMaxMm = Math.Max(first.MeasuredWidthMm, first.MeasuredHeightMm);
            double secondMinMm = Math.Min(second.MeasuredWidthMm, second.MeasuredHeightMm);
            double secondMaxMm = Math.Max(second.MeasuredWidthMm, second.MeasuredHeightMm);

            return Math.Abs(first.EquivalentDiameterMm - second.EquivalentDiameterMm) <= RepairGroupingToleranceMm
                && Math.Abs(firstMinMm - secondMinMm) <= RepairGroupingToleranceMm
                && Math.Abs(firstMaxMm - secondMaxMm) <= RepairGroupingToleranceMm;
        }

        private List<RepairHoleGroup> GroupRepairHoleCandidates(
            List<RepairHoleLoopCandidate> candidates)
        {
            List<RepairHoleGroup> groups = new List<RepairHoleGroup>();
            if (candidates == null || candidates.Count == 0)
            {
                return groups;
            }

            // Rows are created only from malformed loops.  Once a malformed loop
            // identifies a seed family, ALL exact + malformed loops in that same
            // family are attached to the row.  Therefore a Ø4 family with 6
            // malformed + 5 exact members reports Count=11 and Repair acts on 11.
            List<RepairHoleLoopCandidate> malformedCandidates = candidates
                .Where(candidate => candidate != null && !candidate.IsExactCircle)
                .OrderBy(candidate => candidate.Index)
                .ToList();

            HashSet<int> consumedMalformedIndexes = new HashSet<int>();

            foreach (RepairHoleLoopCandidate anchor in malformedCandidates)
            {
                if (consumedMalformedIndexes.Contains(anchor.Index))
                {
                    continue;
                }

                List<RepairHoleLoopCandidate> familyMalformed = malformedCandidates
                    .Where(candidate => AreRepairCandidatesSameFamily(anchor, candidate))
                    .OrderBy(candidate => candidate.Index)
                    .ToList();

                foreach (RepairHoleLoopCandidate member in familyMalformed)
                {
                    consumedMalformedIndexes.Add(member.Index);
                }

                List<RepairHoleLoopCandidate> allFamilyMembers;
                if (!string.IsNullOrWhiteSpace(anchor.FamilyKey))
                {
                    allFamilyMembers = candidates
                        .Where(candidate =>
                            candidate != null
                            && !string.IsNullOrWhiteSpace(candidate.FamilyKey)
                            && string.Equals(
                                candidate.FamilyKey,
                                anchor.FamilyKey,
                                StringComparison.OrdinalIgnoreCase))
                        .OrderBy(candidate => candidate.Index)
                        .ToList();
                }
                else
                {
                    // No source family => preserve legacy behavior and do not pull
                    // exact circles in by size only.
                    allFamilyMembers = familyMalformed;
                }

                double representativeEqDiaMm = familyMalformed
                    .Average(candidate => candidate.EquivalentDiameterMm);
                double representativeWidthMm = familyMalformed
                    .Average(candidate => candidate.MeasuredWidthMm);
                double representativeHeightMm = familyMalformed
                    .Average(candidate => candidate.MeasuredHeightMm);
                double familyDiameterMm = anchor.FamilyDiameterM > 1E-09
                    ? anchor.FamilyDiameterM * 1000.0
                    : representativeEqDiaMm;

                RepairHoleGroup group = new RepairHoleGroup
                {
                    EquivalentDiameterMm = representativeEqDiaMm,
                    WidthMm = representativeWidthMm,
                    HeightMm = representativeHeightMm,
                    FamilyKey = anchor.FamilyKey,
                    FamilyDiameterMm = familyDiameterMm,
                    IsSlotFamily = anchor.IsSlotFamily,
                    SeedSlotWidthMm = anchor.SeedSlotWidthM * 1000.0,
                    SeedSlotLengthMm = anchor.SeedSlotLengthM * 1000.0,
                    DisplayText = anchor.IsSlotFamily
                        ? "Lỗ dài "
                            + (anchor.SeedSlotWidthM * 1000.0).ToString("0.##", CultureInfo.InvariantCulture)
                            + "x"
                            + (anchor.SeedSlotLengthM * 1000.0).ToString("0.##", CultureInfo.InvariantCulture)
                        : (!string.IsNullOrWhiteSpace(anchor.FamilyKey)
                            ? "Lỗ Ø" + familyDiameterMm.ToString("0.00", CultureInfo.InvariantCulture)
                            : "Lỗ méo Ø" + representativeEqDiaMm.ToString("0.00", CultureInfo.InvariantCulture)),
                    Candidates = allFamilyMembers
                };

                double recommendationSourceMm = familyDiameterMm;
                if (TryResolveRecommendedSourceNominalDiameterMm(
                        recommendationSourceMm,
                        out double sourceNominalMm))
                {
                    group.RecommendedSourceNominalMm = sourceNominalMm;
                    group.RecommendedRepairDiametersMm =
                        GetRecommendedRepairDiametersMm(sourceNominalMm);
                    group.RecommendedDisplayText =
                        FormatRecommendedRepairDiameters(group.RecommendedRepairDiametersMm);
                }
                else
                {
                    group.RecommendedSourceNominalMm = null;
                    group.RecommendedRepairDiametersMm = new List<double>();
                    group.RecommendedDisplayText = "-";
                }

                groups.Add(group);

                Debug.WriteLine(
                    "[RH FAMILY] GROUP "
                    + group.DisplayText
                    + ", key="
                    + (string.IsNullOrWhiteSpace(group.FamilyKey) ? "<geometry-only>" : group.FamilyKey)
                    + ", malformed="
                    + group.MalformedCount.ToString(CultureInfo.InvariantCulture)
                    + ", exact="
                    + group.ExactCircleCount.ToString(CultureInfo.InvariantCulture)
                    + ", total="
                    + group.Count.ToString(CultureInfo.InvariantCulture));
            }

            groups.Sort(
                (a, b) =>
                    a.FamilyDiameterMm.CompareTo(b.FamilyDiameterMm));

            return groups;
        }

        private bool TryResolveRecommendedSourceNominalDiameterMm(
            double measuredEquivalentDiameterMm,
            out double sourceNominalMm)
        {
            sourceNominalMm = 0.0;

            if (Math.Abs(measuredEquivalentDiameterMm - 3.0) <= 0.35)
            {
                sourceNominalMm = 3.0;
                return true;
            }

            if (Math.Abs(measuredEquivalentDiameterMm - 4.0) <= 0.35)
            {
                sourceNominalMm = 4.0;
                return true;
            }

            if (Math.Abs(measuredEquivalentDiameterMm - 5.0) <= 0.40)
            {
                sourceNominalMm = 5.0;
                return true;
            }

            if (Math.Abs(measuredEquivalentDiameterMm - 6.0) <= 0.45)
            {
                sourceNominalMm = 6.0;
                return true;
            }

            return false;
        }

        private List<double> GetRecommendedRepairDiametersMm(
            double sourceNominalMm)
        {
            if (Math.Abs(sourceNominalMm - 3.0) <= 0.01)
            {
                return new List<double> { 3.3 };
            }

            if (Math.Abs(sourceNominalMm - 4.0) <= 0.01)
            {
                return new List<double> { 4.1, 4.2 };
            }

            if (Math.Abs(sourceNominalMm - 5.0) <= 0.01)
            {
                return new List<double> { 5.1, 5.2, 5.5 };
            }

            if (Math.Abs(sourceNominalMm - 6.0) <= 0.01)
            {
                return new List<double> { 6.2, 6.5 };
            }

            return new List<double>();
        }

        private string FormatRecommendedRepairDiameters(
            List<double> values)
        {
            if (values == null || values.Count == 0)
            {
                return "-";
            }

            return string.Join(
                " / ",
                values.Select(
                    v => v.ToString(
                        "0.###",
                        CultureInfo.InvariantCulture)));
        }

        private bool TryBuildRepairReferencesForCandidates(
            ModelDoc2 model,
            Face2 sourceFace,
            List<RepairHoleLoopCandidate> candidates,
            out List<double[]> centers,
            out List<double[]> directions,
            out List<Feature> fillFeatures,
            out string message)
        {
            centers = new List<double[]>();
            directions = new List<double[]>();
            fillFeatures = new List<Feature>();
            message = "";

            if (model == null || sourceFace == null || candidates == null || candidates.Count == 0)
            {
                message = "Khong co du lieu ung vien de tao Fill Surface.";
                return false;
            }

            FacePlaneFrame frame = CreateFacePlaneFrame(sourceFace);
            PreserveRepairBoundaryEdges(candidates);

            foreach (RepairHoleLoopCandidate candidate in candidates)
            {
                if (!TryCreateRepairFillSurfaceCenter(
                        model,
                        candidate,
                        frame,
                        out Feature fillFeature,
                        out double[] center)
                    || fillFeature == null
                    || !IsPoint(center))
                {
                    Debug.WriteLine("[REPAIR HOLE] STOP: complete patch unavailable for loop #" + candidate.Index);
                    if (fillFeature != null)
                    {
                        fillFeatures.Add(fillFeature);
                    }
                    CleanupFailedRepairHole(model, null, null, fillFeatures);
                    message = "Không tạo được mặt vá kín cho vòng biên lỗ #" + candidate.Index
                        + " (" + candidate.Edges.Count + " cạnh). Repair Hole đã dừng.";
                    return false;
                }

                fillFeatures.Add(fillFeature);
                centers.Add(center);
                directions.Add(candidate.MajorDirection ?? frame?.AxisU);

                Debug.WriteLine("[REPAIR HOLE] candidate #" + candidate.Index
                    + " Fill Surface created. center=("
                    + (center[0] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + ","
                    + (center[1] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + ","
                    + (center[2] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + ")");
            }

            if (fillFeatures.Count != candidates.Count || centers.Count != candidates.Count)
            {
                Debug.WriteLine("[REPAIR HOLE] STOP: mapping mismatch in TryBuildRepairReferencesForCandidates.");
                CleanupFailedRepairHole(model, null, null, fillFeatures);
                message = "Mapping Fill Surface khong hop le. Repair Hole da dung.";
                return false;
            }

            return true;
        }

        private string GetRepairTargetDescription(RepairHoleBatchItem item)
        {
            if (item == null)
            {
                return "-";
            }

            if (item.RepairAsLoose)
            {
                return item.RepairSlotWidthMm.ToString("0.###", CultureInfo.InvariantCulture)
                    + "x"
                    + item.RepairSlotLengthMm.ToString("0.###", CultureInfo.InvariantCulture);
            }

            return "Ø" + item.RepairDiameterMm.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private bool IsRepairTargetContainingCandidate(
            RepairHoleLoopCandidate candidate,
            RepairHoleBatchItem item,
            FacePlaneFrame frame,
            out string reason)
        {
            reason = "";
            if (candidate == null || item == null || frame == null
                || !IsPoint(candidate.FallbackCenter))
            {
                reason = "Không đủ dữ liệu hình học để kiểm tra biên dạng.";
                return false;
            }

            // V19 fast exact-circle containment: no sampled points are required.
            // Exact circles are analytic and can be compared directly.
            if (candidate.IsExactCircle && candidate.ExactCircleDiameterM > 1E-09)
            {
                double sourceDiaMm = candidate.ExactCircleDiameterM * 1000.0;
                if (!item.RepairAsLoose)
                {
                    if (item.RepairDiameterMm + 0.02 < sourceDiaMm)
                    {
                        reason = "Lỗ tròn nguồn Ø"
                            + sourceDiaMm.ToString("0.###", CultureInfo.InvariantCulture)
                            + " lớn hơn Ø"
                            + item.RepairDiameterMm.ToString("0.###", CultureInfo.InvariantCulture)
                            + ".";
                        return false;
                    }
                    return true;
                }

                if (item.RepairSlotWidthMm + 0.02 < sourceDiaMm
                    || item.RepairSlotLengthMm + 0.02 < sourceDiaMm)
                {
                    reason = "Lỗ tròn nguồn Ø"
                        + sourceDiaMm.ToString("0.###", CultureInfo.InvariantCulture)
                        + " không nằm trọn trong Slot "
                        + item.RepairSlotWidthMm.ToString("0.###", CultureInfo.InvariantCulture)
                        + "x"
                        + item.RepairSlotLengthMm.ToString("0.###", CultureInfo.InvariantCulture)
                        + ".";
                    return false;
                }
                return true;
            }

            if (candidate.SampledPoints == null || candidate.SampledPoints.Count == 0)
            {
                reason = "Không đủ dữ liệu sampled geometry để kiểm tra biên dạng.";
                return false;
            }

            // 0.02 mm only absorbs numerical sampling noise; it is not a size allowance.
            const double toleranceM = 0.00002;
            double[] center = frame.ProjectToPlane(candidate.FallbackCenter);
            if (!IsPoint(center))
            {
                reason = "Không xác định được tâm lỗ hiện tại.";
                return false;
            }

            if (!item.RepairAsLoose)
            {
                double targetRadiusM = item.RepairDiameterMm / 2000.0;
                double maxRadiusM = 0.0;

                foreach (double[] point in candidate.SampledPoints)
                {
                    if (!IsPoint(point))
                    {
                        continue;
                    }

                    double[] delta = Subtract(frame.ProjectToPlane(point), center);
                    double u = Dot(delta, frame.AxisU);
                    double v = Dot(delta, frame.AxisV);
                    double radius = Math.Sqrt(u * u + v * v);
                    maxRadiusM = Math.Max(maxRadiusM, radius);

                    if (radius > targetRadiusM + toleranceM)
                    {
                        reason = "Biên dạng lỗ hiện tại vượt ra ngoài Ø"
                            + item.RepairDiameterMm.ToString("0.###", CultureInfo.InvariantCulture)
                            + ". Kích thước bao tối thiểu khoảng Ø"
                            + (maxRadiusM * 2000.0).ToString("0.###", CultureInfo.InvariantCulture)
                            + ".";
                        return false;
                    }
                }

                return true;
            }

            double widthM = item.RepairSlotWidthMm / 1000.0;
            double lengthM = item.RepairSlotLengthMm / 1000.0;
            if (widthM <= 1E-06 || lengthM <= widthM + 1E-06)
            {
                reason = "Kích thước Slot Repair không hợp lệ.";
                return false;
            }

            double[] direction = candidate.MajorDirection;
            if (IsPoint(direction))
            {
                direction = Subtract(direction, Scale(frame.Normal, Dot(direction, frame.Normal)));
            }
            direction = Normalize(direction) ?? Normalize(frame.AxisU);
            double[] perpendicular = Normalize(Cross(frame.Normal, direction));
            if (!IsPoint(direction) || !IsPoint(perpendicular))
            {
                reason = "Không xác định được hướng Slot Repair.";
                return false;
            }

            double radiusM = widthM / 2.0;
            double halfStraightM = Math.Max(0.0, (lengthM - widthM) / 2.0);

            foreach (double[] point in candidate.SampledPoints)
            {
                if (!IsPoint(point))
                {
                    continue;
                }

                double[] delta = Subtract(frame.ProjectToPlane(point), center);
                double x = Dot(delta, direction);
                double y = Dot(delta, perpendicular);
                double absX = Math.Abs(x);
                bool inside;

                if (absX <= halfStraightM)
                {
                    inside = Math.Abs(y) <= radiusM + toleranceM;
                }
                else
                {
                    double dx = absX - halfStraightM;
                    inside = dx * dx + y * y <= (radiusM + toleranceM) * (radiusM + toleranceM);
                }

                if (!inside)
                {
                    reason = "Biên dạng lỗ hiện tại vượt ra ngoài Slot "
                        + item.RepairSlotWidthMm.ToString("0.###", CultureInfo.InvariantCulture)
                        + "x"
                        + item.RepairSlotLengthMm.ToString("0.###", CultureInfo.InvariantCulture)
                        + ".";
                    return false;
                }
            }

            return true;
        }

        private List<RepairHoleBatchItem> MarkRepairItemsRequiringRebuild(
            Face2 sourceFace,
            List<RepairHoleGroup> groups,
            List<RepairHoleBatchItem> items)
        {
            List<RepairHoleBatchItem> rebuildItems = new List<RepairHoleBatchItem>();
            if (sourceFace == null || groups == null || items == null)
            {
                return rebuildItems;
            }

            FacePlaneFrame frame = CreateFacePlaneFrame(sourceFace);
            foreach (RepairHoleBatchItem item in items)
            {
                item.RequiresRebuildRepair = false;
                RepairHoleGroup group = FindMatchingRepairHoleGroup(groups, item);
                if (group == null || group.Candidates == null || group.Candidates.Count == 0 || frame == null)
                {
                    continue;
                }

                // V19: slot-family size check from the actual Hole Wizard seed.
                // If the requested slot is smaller in width OR length, Delete Face
                // + Patch is mandatory regardless of sampled flat geometry.
                if (item.RepairAsLoose
                    && group.IsSlotFamily
                    && group.SeedSlotWidthMm > 0.0
                    && group.SeedSlotLengthMm > 0.0
                    && (item.RepairSlotWidthMm + 0.02 < group.SeedSlotWidthMm
                        || item.RepairSlotLengthMm + 0.02 < group.SeedSlotLengthMm))
                {
                    item.RequiresRebuildRepair = true;
                    rebuildItems.Add(item);
                    Debug.WriteLine(
                        "[REPAIR HOLE CHECK] SLOT SEED rebuild required. seed="
                        + group.SeedSlotWidthMm.ToString("0.###", CultureInfo.InvariantCulture)
                        + "x"
                        + group.SeedSlotLengthMm.ToString("0.###", CultureInfo.InvariantCulture)
                        + ", repair="
                        + item.RepairSlotWidthMm.ToString("0.###", CultureInfo.InvariantCulture)
                        + "x"
                        + item.RepairSlotLengthMm.ToString("0.###", CultureInfo.InvariantCulture));
                    continue;
                }

                foreach (RepairHoleLoopCandidate candidate in group.Candidates)
                {
                    if (!IsRepairTargetContainingCandidate(candidate, item, frame, out string reason))
                    {
                        item.RequiresRebuildRepair = true;
                        rebuildItems.Add(item);
                        Debug.WriteLine("[REPAIR HOLE CHECK] rebuild required. current="
                            + item.SourceDisplayText
                            + ", repair=" + GetRepairTargetDescription(item)
                            + ", reason=" + reason);
                        break;
                    }
                }
            }

            return rebuildItems;
        }

        private string BuildRebuildRepairWarning(List<RepairHoleBatchItem> rebuildItems)
        {
            if (rebuildItems == null || rebuildItems.Count == 0)
            {
                return "";
            }

            List<string> lines = new List<string>();
            lines.Add("Phát hiện kích thước Repair nhỏ hơn biên dạng lỗ hiện tại:");
            lines.Add("");

            foreach (RepairHoleBatchItem item in rebuildItems.Take(6))
            {
                lines.Add("Lỗ hiện tại: " + item.SourceDisplayText.Replace("Lỗ méo ", "")
                    + "    |    Kích thước Repair: " + GetRepairTargetDescription(item));
            }

            if (rebuildItems.Count > 6)
            {
                lines.Add("... và " + (rebuildItems.Count - 6).ToString(CultureInfo.InvariantCulture) + " nhóm khác.");
            }

            lines.Add("");
            lines.Add("Cần vá lỗ cũ trước rồi tạo lại Hole Wizard.");
            lines.Add("");
            lines.Add("Tiếp tục Repair?");
            return string.Join("\r\n", lines);
        }

        private RepairHoleGroup FindMatchingRepairHoleGroup(
            List<RepairHoleGroup> groups,
            RepairHoleBatchItem item)
        {
            if (groups == null || item == null)
            {
                return null;
            }

            double itemMinMm = Math.Min(item.SourceWidthMm, item.SourceHeightMm);
            double itemMaxMm = Math.Max(item.SourceWidthMm, item.SourceHeightMm);
            double toleranceMm = Math.Max(0.05, RepairGroupingToleranceMm * 2.5);

            RepairHoleGroup best = null;
            double bestScore = double.MaxValue;

            foreach (RepairHoleGroup group in groups)
            {
                double groupMinMm = Math.Min(group.WidthMm, group.HeightMm);
                double groupMaxMm = Math.Max(group.WidthMm, group.HeightMm);
                double eqDiff = Math.Abs(group.EquivalentDiameterMm - item.SourceEquivalentDiameterMm);
                double minDiff = Math.Abs(groupMinMm - itemMinMm);
                double maxDiff = Math.Abs(groupMaxMm - itemMaxMm);

                if (eqDiff > toleranceMm || minDiff > toleranceMm || maxDiff > toleranceMm)
                {
                    continue;
                }

                double score = eqDiff + minDiff + maxDiff;
                if (score < bestScore)
                {
                    bestScore = score;
                    best = group;
                }
            }

            return best;
        }

        private LooseSize CloneRepairLooseSize(LooseSize source, double repairDiameterM)
        {
            if (source == null)
            {
                return null;
            }

            return new LooseSize
            {
                WidthM = repairDiameterM > 1E-06 ? repairDiameterM : source.WidthM,
                LengthM = source.LengthM
            };
        }

        private bool AreSameEntities(object first, object second)
        {
            if (first == null || second == null)
            {
                return false;
            }

            if (ReferenceEquals(first, second) || first == second)
            {
                return true;
            }

            if (IsSameComObject(first, second))
            {
                return true;
            }

            try
            {
                if (swApp != null
                    && swApp.IsSame(first, second) == (int)swObjectEquality.swObjectSame)
                {
                    return true;
                }
            }
            catch
            {
            }

            // IsSamePersistentID expects persistent-reference IDs, not raw Face2/Edge
            // COM objects. The old implementation passed the entities directly and
            // also treated swObjectNotSame (0) as "same", which caused every adjacent
            // face to be rejected as the selected source face.
            try
            {
                ModelDoc2 modelDoc = swApp?.ActiveDoc as ModelDoc2;
                if (modelDoc?.Extension != null)
                {
                    object firstId = modelDoc.Extension.GetPersistReference3(first);
                    object secondId = modelDoc.Extension.GetPersistReference3(second);
                    if (firstId != null
                        && secondId != null
                        && modelDoc.Extension.IsSamePersistentID(firstId, secondId)
                            == (int)swObjectEquality.swObjectSame)
                    {
                        return true;
                    }
                }
            }
            catch
            {
            }

            return false;
        }

        private void DumpDeleteFaceSelectionDiagnostics(
            ModelDoc2 model,
            IList<Face2> faces,
            Face2 sourceFace,
            Dictionary<Face2, int> faceToLoopIndex = null)
        {
            if (model == null || faces == null)
            {
                return;
            }

            Debug.WriteLine(
                "[REPAIR HOLE PATCH] ===== DELETE FACE SELECTION DIAGNOSTICS ("
                + faces.Count.ToString(CultureInfo.InvariantCulture)
                + " faces) =====");

            FacePlaneFrame sourceFrame = sourceFace != null ? CreateFacePlaneFrame(sourceFace) : null;
            double[] sourceNormal = sourceFrame?.Normal;

            for (int i = 0; i < faces.Count; i++)
            {
                Face2 face = faces[i];
                if (face == null)
                {
                    Debug.WriteLine("[REPAIR HOLE PATCH] face[" + i + "]: null");
                    continue;
                }

                int loopIndex = -1;
                if (faceToLoopIndex != null && faceToLoopIndex.TryGetValue(face, out int li))
                {
                    loopIndex = li;
                }

                Surface surface = null;
                try
                {
                    surface = face.GetSurface() as Surface;
                }
                catch
                {
                }

                string surfaceType = "Unknown";
                if (surface != null)
                {
                    if (surface.IsCylinder())
                    {
                        surfaceType = "Cylinder";
                    }
                    else if (surface.IsPlane())
                    {
                        surfaceType = "Plane";
                    }
                    else if (surface.IsCone())
                    {
                        surfaceType = "Cone";
                    }
                    else if (surface.IsSphere())
                    {
                        surfaceType = "Sphere";
                    }
                    else if (surface.IsTorus())
                    {
                        surfaceType = "Torus";
                    }
                    else if (surface.IsBlending())
                    {
                        surfaceType = "Blending";
                    }
                    else
                    {
                        surfaceType = "Type=" + surface.Identity().ToString(CultureInfo.InvariantCulture);
                    }
                }

                Feature owningFeature = null;
                try
                {
                    owningFeature = face.GetFeature() as Feature;
                }
                catch
                {
                }

                string featureName = SafeFeatureName(owningFeature);
                string featureType = owningFeature?.GetTypeName2() ?? "-";

                int edgeCount = 0;
                try
                {
                    edgeCount = face.GetEdgeCount();
                }
                catch
                {
                }

                int loopCount = 0;
                try
                {
                    loopCount = face.GetLoopCount();
                }
                catch
                {
                }

                double area = 0.0;
                try
                {
                    area = face.GetArea();
                }
                catch
                {
                }

                string normalStr = "N/A";
                double[] faceNormal = null;
                if (surface != null && surface.IsPlane())
                {
                    FacePlaneFrame fFrame = CreateFacePlaneFrame(face);
                    faceNormal = fFrame?.Normal;
                    if (faceNormal != null)
                    {
                        normalStr = FormatRepairPoint(faceNormal);
                    }
                }

                bool isSourceFace = AreSameEntities(face, sourceFace);
                bool isFillSurfaceTemp = (featureName != null && featureName.IndexOf("RH-F", StringComparison.OrdinalIgnoreCase) >= 0)
                    || string.Equals(featureType, "FillSurface", StringComparison.OrdinalIgnoreCase);
                bool isFlatPatternGen = string.Equals(featureType, "FlatPattern", StringComparison.OrdinalIgnoreCase);

                bool isOppositePlanarFace = false;
                if (faceNormal != null && sourceNormal != null)
                {
                    double dot = Dot(faceNormal, sourceNormal);
                    if (dot < -0.9)
                    {
                        isOppositePlanarFace = true;
                    }
                }

                bool isHoleSideFace = !isSourceFace && !isFillSurfaceTemp && !isOppositePlanarFace
                    && (surfaceType == "Cylinder" || surfaceType == "Cone" || (faceNormal != null && sourceNormal != null && Math.Abs(Dot(faceNormal, sourceNormal)) <= 0.7));

                string classification = "UNKNOWN";
                if (isSourceFace)
                {
                    classification = "SOURCE_PLANAR_FACE (ERROR)";
                }
                else if (isFillSurfaceTemp)
                {
                    classification = "FILL_SURFACE_TEMP_FACE (ERROR)";
                }
                else if (isOppositePlanarFace)
                {
                    classification = "OPPOSITE_PLANAR_FACE (ERROR)";
                }
                else if (isHoleSideFace)
                {
                    classification = "HOLE_SIDE_FACE (VALID)";
                }

                Debug.WriteLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "[REPAIR HOLE PATCH] face[{0}]: loop={1}, surf={2}, feat={3} ({4}), edges={5}, loops={6}, area={7:E3}m2, norm={8}, class={9}, flatPatternGen={10}",
                    i,
                    loopIndex >= 0 ? loopIndex.ToString(CultureInfo.InvariantCulture) : "-",
                    surfaceType,
                    featureName,
                    featureType,
                    edgeCount,
                    loopCount,
                    area,
                    normalStr,
                    classification,
                    isFlatPatternGen));
            }

            Debug.WriteLine("[REPAIR HOLE PATCH] ========================================================");
        }

        private bool TrySelectRepairFaces(ModelDoc2 model, IList<Face2> faces)
        {
            if (model == null || faces == null || faces.Count == 0)
            {
                return false;
            }

            model.ClearSelection2(All: true);
            int selectedCount = 0;

            for (int i = 0; i < faces.Count; i++)
            {
                Face2 face = faces[i];
                if (face == null)
                {
                    continue;
                }

                bool append = selectedCount > 0;
                bool ok = false;
                try
                {
                    if (face is Entity entity)
                    {
                        ok = entity.Select4(append, null);
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("[REPAIR HOLE PATCH] face " + i + " Select4 exception: " + ex.Message);
                }

                Debug.WriteLine("[REPAIR HOLE PATCH] face " + i + " selected=" + ok);
                if (ok)
                {
                    selectedCount++;
                }
            }

            SelectionMgr selMgr = model.SelectionManager as SelectionMgr;
            int swSelected = selMgr?.GetSelectedObjectCount2(-1) ?? 0;

            Debug.WriteLine(
                "[REPAIR HOLE PATCH] selection verify. requested="
                + faces.Count.ToString(CultureInfo.InvariantCulture)
                + ", Select4Success="
                + selectedCount.ToString(CultureInfo.InvariantCulture)
                + ", SWSelected="
                + swSelected.ToString(CultureInfo.InvariantCulture));

            return selectedCount == faces.Count && swSelected == faces.Count;
        }

        private int GetFeatureCountSafe(ModelDoc2 model)
        {
            if (model == null)
            {
                return 0;
            }

            try
            {
                return model.GetFeatureCount();
            }
            catch
            {
                return 0;
            }
        }

        private Feature FindNewDeleteFaceFeature(ModelDoc2 model, int beforeFeatureCount)
        {
            if (model == null)
            {
                return null;
            }

            try
            {
                Feature latest = null;
                Feature feat = model.FirstFeature() as Feature;
                int count = 0;
                while (feat != null)
                {
                    count++;
                    if (count > beforeFeatureCount)
                    {
                        string typeName = feat.GetTypeName2();
                        if (string.Equals(typeName, "DeleteFace", StringComparison.OrdinalIgnoreCase)
                            || typeName.IndexOf("DeleteFace", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            return feat;
                        }

                        latest = feat;
                    }

                    feat = feat.GetNextFeature() as Feature;
                }

                return latest;
            }
            catch
            {
                return null;
            }
        }

        private Feature FindFlatPatternFeature(ModelDoc2 model)
        {
            if (model == null)
            {
                return null;
            }

            try
            {
                Feature feat = model.FirstFeature() as Feature;
                while (feat != null)
                {
                    if (string.Equals(feat.GetTypeName2(), "FlatPattern", StringComparison.OrdinalIgnoreCase))
                    {
                        return feat;
                    }

                    feat = feat.GetNextFeature() as Feature;
                }
            }
            catch
            {
            }

            return null;
        }

        private bool TryDeleteFaceWithFlatPatternWorkflow(
            ModelDoc2 model,
            IList<Face2> faces,
            Face2 sourceFace,
            out Feature deleteFaceFeature,
            out string error)
        {
            deleteFaceFeature = null;
            error = null;

            if (model == null || faces == null || faces.Count == 0)
            {
                error = "Không có mặt thành lỗ hợp lệ để Delete Face.";
                return false;
            }

            Feature flatPatternFeat = null;
            try
            {
                flatPatternFeat = sourceFace?.GetFeature() as Feature;
                if (flatPatternFeat == null || !string.Equals(flatPatternFeat.GetTypeName2(), "FlatPattern", StringComparison.OrdinalIgnoreCase))
                {
                    flatPatternFeat = FindFlatPatternFeature(model);
                }
            }
            catch
            {
            }

            if (flatPatternFeat == null)
            {
                error = "Không tìm thấy feature FlatPattern trong mô hình.";
                return false;
            }

            Debug.WriteLine("[REPAIR HOLE PATCH] FlatPattern workflow starting for: " + SafeFeatureName(flatPatternFeat));

            List<object> persistRefs = new List<object>();
            foreach (Face2 f in faces)
            {
                object pRef = TryGetRepairPersistentReference(model, f);
                if (pRef != null)
                {
                    persistRefs.Add(pRef);
                }
            }

            bool wasSuppressed = false;
            try
            {
                object suppVal = flatPatternFeat.IsSuppressed2((int)swInConfigurationOpts_e.swThisConfiguration, null);
                if (suppVal is bool[] arr && arr.Length > 0)
                {
                    wasSuppressed = arr[0];
                }
            }
            catch
            {
            }

            if (wasSuppressed)
            {
                return false;
            }

            int beforeCount = GetFeatureCountSafe(model);
            bool patched = false;

            try
            {
                Debug.WriteLine("[REPAIR HOLE PATCH] Suppressing FlatPattern feature to enter folded state...");
                flatPatternFeat.SetSuppression2(
                    (int)swFeatureSuppressionAction_e.swSuppressFeature,
                    (int)swInConfigurationOpts_e.swThisConfiguration,
                    null);
                model.EditRebuild3();

                List<Face2> foldedFaces = new List<Face2>();
                foreach (object pRef in persistRefs)
                {
                    int err;
                    object restored = model.Extension.GetObjectByPersistReference3(pRef, out err);
                    if (restored is Face2 rf)
                    {
                        foldedFaces.Add(rf);
                    }
                }

                Debug.WriteLine("[REPAIR HOLE PATCH] Folded faces resolved: " + foldedFaces.Count + "/" + faces.Count);

                if (foldedFaces.Count < faces.Count)
                {
                    foreach (Face2 f in faces)
                    {
                        if (foldedFaces.Any(ff => AreSameEntities(ff, f)))
                        {
                            continue;
                        }

                        Feature feat = f.GetFeature() as Feature;
                        if (feat != null && !string.Equals(feat.GetTypeName2(), "FlatPattern", StringComparison.OrdinalIgnoreCase))
                        {
                            List<Face2> featFaces = GetFeatureFaces(feat);
                            foreach (Face2 ff in featFaces)
                            {
                                Surface s = ff.GetSurface() as Surface;
                                if (s != null && (s.IsCylinder() || s.IsCone()))
                                {
                                    if (!foldedFaces.Any(existing => AreSameEntities(existing, ff)))
                                    {
                                        foldedFaces.Add(ff);
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }

                if (foldedFaces.Count == faces.Count && TrySelectRepairFaces(model, foldedFaces))
                {
                    patched = model.Extension.InsertDeleteFace((int)swFaceDeleteOption_e.swFaceDelete_Patch);
                    Debug.WriteLine("[REPAIR HOLE PATCH] Folded InsertDeleteFace(Patch) returned=" + patched);
                    if (!patched)
                    {
                        try
                        {
                            patched = model.InsertDeleteFace2(1);
                        }
                        catch
                        {
                        }
                    }

                    if (patched)
                    {
                        model.EditRebuild3();
                        deleteFaceFeature = FindNewDeleteFaceFeature(model, beforeCount);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE PATCH] FlatPattern suppression workflow exception: " + ex.Message);
            }
            finally
            {
                try
                {
                    Debug.WriteLine("[REPAIR HOLE PATCH] Restoring FlatPattern unsuppression...");
                    flatPatternFeat.SetSuppression2(
                        (int)swFeatureSuppressionAction_e.swUnSuppressFeature,
                        (int)swInConfigurationOpts_e.swThisConfiguration,
                        null);
                    model.EditRebuild3();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("[REPAIR HOLE PATCH] Unsuppress FlatPattern exception: " + ex.Message);
                }
            }

            return patched;
        }

        private bool TryDeleteAndPatchRepairFaces(
            ModelDoc2 model,
            IList<Face2> faces,
            Face2 sourceFace,
            Dictionary<Face2, int> faceToLoopIndex,
            out Feature deleteFaceFeature,
            out string error)
        {
            deleteFaceFeature = null;
            error = null;

            if (model == null || faces == null || faces.Count == 0)
            {
                error = "Không có mặt thành lỗ hợp lệ.";
                return false;
            }

            DumpDeleteFaceSelectionDiagnostics(model, faces, sourceFace, faceToLoopIndex);

            if (!TrySelectRepairFaces(model, faces))
            {
                error = "Không chọn được đầy đủ các mặt thành lỗ ("
                    + faces.Count.ToString(CultureInfo.InvariantCulture)
                    + " mặt).";
                return false;
            }

            int beforeFeatureCount = GetFeatureCountSafe(model);
            bool ok = false;

            try
            {
                ModelDocExtension ext = model.Extension;
                if (ext != null)
                {
                    ok = ext.InsertDeleteFace((int)swFaceDeleteOption_e.swFaceDelete_Patch);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine(
                    "[REPAIR HOLE PATCH] InsertDeleteFace exception: "
                    + ex.GetType().Name
                    + " - "
                    + ex.Message);
            }

            Debug.WriteLine(
                "[REPAIR HOLE PATCH] InsertDeleteFace(Patch) returned="
                + ok);

            if (!ok)
            {
                try
                {
                    ok = model.InsertDeleteFace2(1);
                    Debug.WriteLine(
                        "[REPAIR HOLE PATCH] IModelDoc2.InsertDeleteFace2(1) returned="
                        + ok);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine(
                        "[REPAIR HOLE PATCH] InsertDeleteFace2 exception: "
                        + ex.GetType().Name
                        + " - "
                        + ex.Message);
                }
            }

            if (!ok)
            {
                bool isFlatPattern = false;
                try
                {
                    Feature owningFeat = sourceFace?.GetFeature() as Feature;
                    if (owningFeat != null && string.Equals(owningFeat.GetTypeName2(), "FlatPattern", StringComparison.OrdinalIgnoreCase))
                    {
                        isFlatPattern = true;
                    }
                }
                catch
                {
                }

                if (isFlatPattern)
                {
                    Debug.WriteLine("[REPAIR HOLE PATCH] Direct Delete Face returned false on FlatPattern face. Trying FlatPattern rollback workflow...");
                    ok = TryDeleteFaceWithFlatPatternWorkflow(model, faces, sourceFace, out deleteFaceFeature, out string fpError);
                    if (ok)
                    {
                        return true;
                    }

                    if (!string.IsNullOrWhiteSpace(fpError))
                    {
                        error = fpError;
                        return false;
                    }
                }

                error = "SOLIDWORKS rejected Delete Face + Patch.";
                return false;
            }

            model.EditRebuild3();

            deleteFaceFeature = FindNewDeleteFaceFeature(model, beforeFeatureCount);
            if (deleteFaceFeature != null)
            {
                deleteFaceFeature.Name = MakeUniqueFeatureName(
                    model,
                    "RH-Patch-DeleteFace");
            }

            Debug.WriteLine(
                "[REPAIR HOLE PATCH] Delete Face + Patch success. feature="
                + SafeFeatureName(deleteFaceFeature));
            return true;
        }

        private List<Face2> GetRepairHoleSideFaces(
            Face2 sourceFace,
            RepairHoleGroup group,
            out Dictionary<Face2, int> faceToLoopIndex)
        {
            faceToLoopIndex = new Dictionary<Face2, int>();
            List<Face2> allSideFaces = new List<Face2>();
            if (sourceFace == null || group?.Candidates == null)
            {
                return allSideFaces;
            }

            Debug.WriteLine(
                "[REPAIR HOLE PATCH] scanning adjacent faces. group="
                + group.EquivalentDiameterMm.ToString("0.###", CultureInfo.InvariantCulture)
                + "mm, candidates="
                + group.Candidates.Count.ToString(CultureInfo.InvariantCulture));

            foreach (RepairHoleLoopCandidate candidate in group.Candidates)
            {
                if (candidate?.Edges == null)
                {
                    continue;
                }

                List<Face2> loopSideFaces = new List<Face2>();

                for (int edgeIndex = 0; edgeIndex < candidate.Edges.Count; edgeIndex++)
                {
                    Edge edge = candidate.Edges[edgeIndex];
                    if (edge == null)
                    {
                        continue;
                    }

                    try
                    {
                        Array adjacent = edge.GetTwoAdjacentFaces2() as Array;
                        Debug.WriteLine(
                            "[RH SIDEFACE] loop="
                            + candidate.Index.ToString(CultureInfo.InvariantCulture)
                            + " edge="
                            + edgeIndex.ToString(CultureInfo.InvariantCulture)
                            + " adjacentCount="
                            + ((adjacent == null) ? "0" : adjacent.Length.ToString(CultureInfo.InvariantCulture)));

                        if (adjacent == null)
                        {
                            continue;
                        }

                        foreach (object obj in adjacent)
                        {
                            Face2 face = obj as Face2;
                            if (face == null)
                            {
                                Debug.WriteLine("[RH SIDEFACE]   REJECT null");
                                continue;
                            }

                            bool sameSource = AreSameEntities(face, sourceFace);
                            Feature feat = null;
                            Surface surf = null;
                            Body2 body = null;
                            try { feat = face.GetFeature() as Feature; } catch { }
                            try { surf = face.GetSurface() as Surface; } catch { }
                            try { body = face.GetBody() as Body2; } catch { }

                            string surfaceText = "Unknown";
                            try
                            {
                                if (surf != null)
                                {
                                    if (surf.IsPlane()) surfaceText = "Plane";
                                    else if (surf.IsCylinder()) surfaceText = "Cylinder";
                                    else if (surf.IsCone()) surfaceText = "Cone";
                                    else surfaceText = "Other";
                                }
                            }
                            catch
                            {
                            }

                            Debug.WriteLine(
                                "[RH SIDEFACE]   sameSource="
                                + sameSource
                                + ", bodyType="
                                + ((body == null) ? "<null>" : body.GetType().ToString(CultureInfo.InvariantCulture))
                                + ", surf="
                                + surfaceText
                                + ", feat="
                                + SafeFeatureName(feat)
                                + " ("
                                + ((feat == null) ? "" : feat.GetTypeName2())
                                + ")");

                            if (sameSource)
                            {
                                Debug.WriteLine("[RH SIDEFACE]   REJECT sourceFace");
                                continue;
                            }

                            string featureName = SafeFeatureName(feat) ?? "";
                            if (featureName.IndexOf("RH-F", StringComparison.OrdinalIgnoreCase) >= 0
                                || featureName.IndexOf("RH-DelSurf", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                Debug.WriteLine("[RH SIDEFACE]   REJECT temporary Repair feature");
                                continue;
                            }

                            if (!loopSideFaces.Any(existing => AreSameEntities(existing, face)))
                            {
                                loopSideFaces.Add(face);
                                Debug.WriteLine("[RH SIDEFACE]   ACCEPT");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine(
                            "[REPAIR HOLE PATCH] adjacent face read failed for loop #"
                            + candidate.Index.ToString(CultureInfo.InvariantCulture)
                            + ": "
                            + ex.Message);
                    }
                }

                Debug.WriteLine(
                    "[REPAIR HOLE PATCH] loop "
                    + candidate.Index.ToString(CultureInfo.InvariantCulture)
                    + " sideFaces="
                    + loopSideFaces.Count.ToString(CultureInfo.InvariantCulture));

                foreach (Face2 sideFace in loopSideFaces)
                {
                    if (!allSideFaces.Any(existing => AreSameEntities(existing, sideFace)))
                    {
                        allSideFaces.Add(sideFace);
                        faceToLoopIndex[sideFace] = candidate.Index;
                    }
                }
            }

            Debug.WriteLine(
                "[REPAIR HOLE PATCH] TOTAL hole side faces = "
                + allSideFaces.Count.ToString(CultureInfo.InvariantCulture));

            return allSideFaces;
        }

        private Face2 FindMatchingPlanarFace(ModelDoc2 model, FacePlaneFrame frame)
        {
            if (model == null || frame == null)
            {
                return null;
            }

            try
            {
                PartDoc part = model as PartDoc;
                if (part == null)
                {
                    return null;
                }

                object[] bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
                if (bodies == null || bodies.Length == 0)
                {
                    return null;
                }

                foreach (object bObj in bodies)
                {
                    if (!(bObj is Body2 body))
                    {
                        continue;
                    }

                    object[] faces = body.GetFaces() as object[];
                    if (faces == null)
                    {
                        continue;
                    }

                    foreach (object fObj in faces)
                    {
                        if (!(fObj is Face2 f))
                        {
                            continue;
                        }

                        if (!IsPlanarFace(f))
                        {
                            continue;
                        }

                        FacePlaneFrame fFrame = CreateFacePlaneFrame(f);
                        if (fFrame == null)
                        {
                            continue;
                        }

                        double dot = Dot(fFrame.Normal, frame.Normal);
                        if (dot > 0.999)
                        {
                            double dist = Math.Abs(Dot(Subtract(fFrame.Origin, frame.Origin), frame.Normal));
                            if (dist < 1E-05)
                            {
                                Debug.WriteLine("[REPAIR HOLE] Found matching planar face via geometry fallback.");
                                return f;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE] FindMatchingPlanarFace failed: " + ex.Message);
            }

            return null;
        }


        private Feature GetRepairFlatPatternFeature(ModelDoc2 model, Face2 sourceFace)
        {
            Feature feature = null;
            try
            {
                feature = sourceFace?.GetFeature() as Feature;
                if (feature != null
                    && string.Equals(feature.GetTypeName2(), "FlatPattern", StringComparison.OrdinalIgnoreCase))
                {
                    return feature;
                }
            }
            catch
            {
            }

            return FindFlatPatternFeature(model);
        }

        private bool TryGetFeatureSuppressedState(Feature feature, out bool suppressed)
        {
            suppressed = false;
            if (feature == null)
            {
                return false;
            }

            try
            {
                object raw = feature.IsSuppressed2(
                    (int)swInConfigurationOpts_e.swThisConfiguration,
                    null);

                if (raw is bool value)
                {
                    suppressed = value;
                    return true;
                }

                if (raw is bool[] values && values.Length > 0)
                {
                    suppressed = values[0];
                    return true;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE FP] read suppression state failed: " + ex.Message);
            }

            return false;
        }

        private bool TrySetRepairFlatPatternSuppressed(
            ModelDoc2 model,
            Feature flatPatternFeature,
            bool suppress)
        {
            if (model == null || flatPatternFeature == null)
            {
                return false;
            }

            try
            {
                int action = suppress
                    ? (int)swFeatureSuppressionAction_e.swSuppressFeature
                    : (int)swFeatureSuppressionAction_e.swUnSuppressFeature;

                flatPatternFeature.SetSuppression2(
                    action,
                    (int)swInConfigurationOpts_e.swThisConfiguration,
                    null);

                model.EditRebuild3();

                bool stateKnown = TryGetFeatureSuppressedState(
                    flatPatternFeature,
                    out bool isSuppressed);

                Debug.WriteLine(
                    "[REPAIR HOLE FP] FlatPattern "
                    + (suppress ? "suppress" : "unsuppress")
                    + ". feature="
                    + SafeFeatureName(flatPatternFeature)
                    + ", stateKnown="
                    + stateKnown
                    + ", suppressed="
                    + isSuppressed);

                return !stateKnown || isSuppressed == suppress;
            }
            catch (Exception ex)
            {
                Debug.WriteLine(
                    "[REPAIR HOLE FP] set suppression failed: "
                    + ex.GetType().Name
                    + " - "
                    + ex.Message);
                return false;
            }
        }

        private object TryGetRepairEntityPersistentReference(ModelDoc2 model, object entity)
        {
            if (model == null || entity == null)
            {
                return null;
            }

            try
            {
                return model.Extension.GetPersistReference3(entity);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(
                    "[REPAIR HOLE] entity persistent reference failed: "
                    + ex.GetType().Name
                    + " - "
                    + ex.Message);
                return null;
            }
        }

        private object TryRestoreRepairEntity(ModelDoc2 model, object persistReference)
        {
            if (model == null || persistReference == null)
            {
                return null;
            }

            try
            {
                int errorCode;
                object restored = model.Extension.GetObjectByPersistReference3(
                    persistReference,
                    out errorCode);
                Debug.WriteLine(
                    "[REPAIR HOLE] restore persistent entity. errorCode="
                    + errorCode.ToString(CultureInfo.InvariantCulture)
                    + ", type="
                    + ((restored == null) ? "null" : restored.GetType().FullName));
                return restored;
            }
            catch (Exception ex)
            {
                Debug.WriteLine(
                    "[REPAIR HOLE] restore persistent entity failed: "
                    + ex.GetType().Name
                    + " - "
                    + ex.Message);
                return null;
            }
        }

        private double SafeRepairFaceArea(Face2 face)
        {
            if (face == null)
            {
                return 0.0;
            }

            try
            {
                return Math.Abs(face.GetArea());
            }
            catch
            {
                return 0.0;
            }
        }

        private void AddUniqueRepairFace(List<Face2> faces, Face2 face)
        {
            if (faces == null || face == null)
            {
                return;
            }

            if (!faces.Any(existing => AreSameEntities(existing, face)))
            {
                faces.Add(face);
            }
        }

        private void AddUniqueRepairEdge(List<Edge> edges, Edge edge)
        {
            if (edges == null || edge == null)
            {
                return;
            }

            if (!edges.Any(existing => AreSameEntities(existing, edge)))
            {
                edges.Add(edge);
            }
        }

        private int GetRepairFeatureTypePriority(string featureType)
        {
            if (string.IsNullOrWhiteSpace(featureType))
            {
                return 0;
            }

            if (featureType.IndexOf("HoleWzd", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return 100;
            }

            if (featureType.IndexOf("Pattern", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return 90;
            }

            if (featureType.IndexOf("Cut", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return 80;
            }

            return 10;
        }

        private string GetRepairHoleWizardSeedInfoCacheKey(Feature feature)
        {
            if (feature == null)
            {
                return "";
            }

            string type = "";
            try
            {
                type = feature.GetTypeName2() ?? "";
            }
            catch
            {
                type = "";
            }

            return type + "|" + SafeFeatureName(feature);
        }

        private bool TryReadRepairHoleWizardSeedScalars(
            IWizardHoleFeatureData2 data,
            double preferredDiameterM,
            out RepairHoleWizardSeedInfo info)
        {
            info = null;
            if (data == null)
            {
                return false;
            }

            List<double> values = new List<double>();
            TryAddPositiveHoleWizardValue(values, () => data.Diameter);
            TryAddPositiveHoleWizardValue(values, () => data.HoleDiameter);
            TryAddPositiveHoleWizardValue(values, () => data.ThruHoleDiameter);
            if (values.Count == 0)
            {
                return false;
            }

            double diameterM = preferredDiameterM > 1E-09
                ? GetNearestValue(values, preferredDiameterM)
                : values[0];

            if (double.IsNaN(diameterM)
                || double.IsInfinity(diameterM)
                || diameterM <= 1E-09)
            {
                return false;
            }

            // For Hole Wizard slots the diameter fields represent the slot width.
            // Reading Length is scalar/read-only and normally does not require
            // AccessSelections.  A circle returns no valid slot length here.
            double slotWidthM = values.Min();
            double slotLengthM = 0.0;
            try
            {
                slotLengthM = data.Length;
            }
            catch
            {
                slotLengthM = 0.0;
            }

            bool isSlot = slotWidthM > 1E-09
                && !double.IsNaN(slotLengthM)
                && !double.IsInfinity(slotLengthM)
                && slotLengthM > slotWidthM + 1E-06;

            info = new RepairHoleWizardSeedInfo
            {
                DiameterM = diameterM,
                IsSlot = isSlot,
                SlotWidthM = isSlot ? slotWidthM : 0.0,
                SlotLengthM = isSlot ? slotLengthM : 0.0,
                UsedSelectionAccessFallback = false
            };
            return true;
        }

        /// <summary>
        /// V22 silent-first Hole Wizard reader.
        /// Normal path:
        /// GetDefinition -> read scalar values -> cache.
        /// It does NOT select the feature, open PropertyManager, edit the feature,
        /// or rebuild the model. AccessSelections is used only as a compatibility
        /// fallback when direct scalar reading returns no usable diameter.
        /// </summary>
        private bool TryGetRepairHoleWizardSeedInfoSilent(
            ModelDoc2 model,
            Feature feature,
            double preferredDiameterM,
            out RepairHoleWizardSeedInfo info)
        {
            info = null;
            if (model == null || feature == null)
            {
                return false;
            }

            string cacheKey = GetRepairHoleWizardSeedInfoCacheKey(feature);
            if (!string.IsNullOrWhiteSpace(cacheKey)
                && repairHoleWizardSeedInfoCache.TryGetValue(
                    cacheKey,
                    out RepairHoleWizardSeedInfo cached)
                && cached != null
                && cached.DiameterM > 1E-09)
            {
                info = cached;
                Debug.WriteLine(
                    "[RH SILENT READ] cache HIT. feature="
                    + SafeFeatureName(feature)
                    + ", diameter="
                    + (cached.DiameterM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                    + "mm"
                    + (cached.IsSlot
                        ? ", slot="
                            + (cached.SlotWidthM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                            + "x"
                            + (cached.SlotLengthM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                            + "mm"
                        : ", slot=False"));
                return true;
            }

            IWizardHoleFeatureData2 data = null;
            bool accessed = false;
            try
            {
                data = feature.GetDefinition() as IWizardHoleFeatureData2;
                if (data == null)
                {
                    return false;
                }

                // Fast/silent path first. Scalar Hole Wizard values are normally
                // available directly from GetDefinition().
                if (TryReadRepairHoleWizardSeedScalars(
                        data,
                        preferredDiameterM,
                        out RepairHoleWizardSeedInfo directInfo))
                {
                    info = directInfo;
                    if (!string.IsNullOrWhiteSpace(cacheKey))
                    {
                        repairHoleWizardSeedInfoCache[cacheKey] = directInfo;
                    }

                    Debug.WriteLine(
                        "[RH SILENT READ] cache MISS. feature="
                        + SafeFeatureName(feature)
                        + ", access=NONE"
                        + ", diameter="
                        + (directInfo.DiameterM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                        + "mm"
                        + (directInfo.IsSlot
                            ? ", slot="
                                + (directInfo.SlotWidthM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                                + "x"
                                + (directInfo.SlotLengthM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                                + "mm"
                            : ", slot=False"));
                    return true;
                }

                // Compatibility fallback only.  This should be uncommon and is
                // immediately released after the scalar values are read.
                try
                {
                    accessed = data.AccessSelections(model, null);
                }
                catch
                {
                    accessed = false;
                }

                if (!accessed
                    || !TryReadRepairHoleWizardSeedScalars(
                        data,
                        preferredDiameterM,
                        out RepairHoleWizardSeedInfo fallbackInfo))
                {
                    Debug.WriteLine(
                        "[RH SILENT READ] FAILED. feature="
                        + SafeFeatureName(feature)
                        + ", direct=no-data"
                        + ", fallbackAccess="
                        + accessed);
                    return false;
                }

                fallbackInfo.UsedSelectionAccessFallback = true;
                info = fallbackInfo;
                if (!string.IsNullOrWhiteSpace(cacheKey))
                {
                    repairHoleWizardSeedInfoCache[cacheKey] = fallbackInfo;
                }

                Debug.WriteLine(
                    "[RH SILENT READ] cache MISS. feature="
                    + SafeFeatureName(feature)
                    + ", access=FALLBACK"
                    + ", diameter="
                    + (fallbackInfo.DiameterM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                    + "mm"
                    + (fallbackInfo.IsSlot
                        ? ", slot="
                            + (fallbackInfo.SlotWidthM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                            + "x"
                            + (fallbackInfo.SlotLengthM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                            + "mm"
                        : ", slot=False"));
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine(
                    "[RH SILENT READ] exception. feature="
                    + SafeFeatureName(feature)
                    + ", error="
                    + ex.GetType().Name
                    + " - "
                    + ex.Message);
                info = null;
                return false;
            }
            finally
            {
                if (data != null && accessed)
                {
                    try
                    {
                        data.ReleaseSelectionAccess();
                    }
                    catch
                    {
                    }
                }
            }
        }

        private bool TryGetRepairHoleWizardDiameter(
            ModelDoc2 model,
            Feature feature,
            double preferredDiameterM,
            out double diameterM)
        {
            diameterM = 0.0;
            if (!TryGetRepairHoleWizardSeedInfoSilent(
                    model,
                    feature,
                    preferredDiameterM,
                    out RepairHoleWizardSeedInfo info)
                || info == null)
            {
                return false;
            }

            diameterM = info.DiameterM;
            return diameterM > 1E-09;
        }

        private bool TryGetRepairHoleWizardSlotSize(
            ModelDoc2 model,
            Feature feature,
            out double widthM,
            out double lengthM)
        {
            widthM = 0.0;
            lengthM = 0.0;

            if (!TryGetRepairHoleWizardSeedInfoSilent(
                    model,
                    feature,
                    0.0,
                    out RepairHoleWizardSeedInfo info)
                || info == null
                || !info.IsSlot)
            {
                return false;
            }

            widthM = info.SlotWidthM;
            lengthM = info.SlotLengthM;

            Debug.WriteLine(
                "[RH SLOT SEED] feature="
                + SafeFeatureName(feature)
                + ", width="
                + (widthM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                + "mm, length="
                + (lengthM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                + "mm, silent=True");

            return widthM > 1E-09
                && lengthM > widthM + 1E-06;
        }

        private bool TryGetRepairPatternSeedHoleInfo(
            ModelDoc2 model,
            Feature patternFeature,
            double preferredDiameterM,
            out Feature seedFeature,
            out double seedDiameterM,
            out int instanceCount)
        {
            seedFeature = null;
            seedDiameterM = 0.0;
            instanceCount = -1;

            if (model == null || patternFeature == null)
            {
                return false;
            }

            ICurveDrivenPatternFeatureData data = null;
            bool accessed = false;
            bool usedPatternAccessFallback = false;
            try
            {
                data = patternFeature.GetDefinition() as ICurveDrivenPatternFeatureData;
                if (data == null)
                {
                    Debug.WriteLine(
                        "[RH SEED MAP] feature is not ICurveDrivenPatternFeatureData: "
                        + SafeFeatureName(patternFeature));
                    return false;
                }

                // V22: try all read-only pattern scalar/reference properties before
                // requesting selection access.
                try
                {
                    instanceCount = data.D1InstanceCount;
                }
                catch
                {
                    instanceCount = -1;
                }

                object rawFeatures = null;
                try
                {
                    rawFeatures = data.PatternFeatureArray;
                }
                catch
                {
                    rawFeatures = null;
                }

                // Some SolidWorks versions require AccessSelections for
                // PatternFeatureArray. Use it only if the silent read returned
                // nothing, then release it before opening the seed HoleWzd data.
                if (rawFeatures == null)
                {
                    try
                    {
                        accessed = data.AccessSelections(model, null);
                        usedPatternAccessFallback = accessed;
                    }
                    catch
                    {
                        accessed = false;
                    }

                    if (accessed)
                    {
                        try
                        {
                            if (instanceCount < 0)
                            {
                                instanceCount = data.D1InstanceCount;
                            }
                        }
                        catch
                        {
                        }

                        try
                        {
                            rawFeatures = data.PatternFeatureArray;
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine(
                                "[RH SEED MAP] PatternFeatureArray fallback read failed. pattern="
                                + SafeFeatureName(patternFeature)
                                + ", error="
                                + ex.Message);
                        }
                    }
                }

                List<Feature> seeds = new List<Feature>();
                if (rawFeatures is Array array)
                {
                    foreach (object obj in array)
                    {
                        if (obj is Feature feature)
                        {
                            seeds.Add(feature);
                        }
                    }
                }
                else if (rawFeatures is Feature singleFeature)
                {
                    seeds.Add(singleFeature);
                }

                if (accessed)
                {
                    try
                    {
                        data.ReleaseSelectionAccess();
                    }
                    catch
                    {
                    }
                    accessed = false;
                }

                double bestDelta = double.MaxValue;
                foreach (Feature candidateSeed in seeds)
                {
                    string type = "";
                    try
                    {
                        type = candidateSeed.GetTypeName2() ?? "";
                    }
                    catch
                    {
                    }

                    if (type.IndexOf("HoleWzd", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    if (!TryGetRepairHoleWizardDiameter(
                            model,
                            candidateSeed,
                            preferredDiameterM,
                            out double diameter))
                    {
                        continue;
                    }

                    double delta = preferredDiameterM > 1E-09
                        ? Math.Abs(diameter - preferredDiameterM)
                        : 0.0;
                    if (seedFeature == null || delta < bestDelta)
                    {
                        seedFeature = candidateSeed;
                        seedDiameterM = diameter;
                        bestDelta = delta;
                    }
                }

                Debug.WriteLine(
                    "[RH SEED MAP] pattern="
                    + SafeFeatureName(patternFeature)
                    + ", seed="
                    + SafeFeatureName(seedFeature)
                    + ", seedDia="
                    + ((seedDiameterM > 1E-09)
                        ? (seedDiameterM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm"
                        : "n/a")
                    + ", D1Instances="
                    + instanceCount.ToString(CultureInfo.InvariantCulture)
                    + ", patternAccess="
                    + (rawFeatures == null
                        ? "FAILED"
                        : (usedPatternAccessFallback ? "FALLBACK" : "SILENT")));

                return seedFeature != null && seedDiameterM > 1E-09;
            }
            catch (Exception ex)
            {
                Debug.WriteLine(
                    "[RH SEED MAP] pattern seed read failed. pattern="
                    + SafeFeatureName(patternFeature)
                    + ", error="
                    + ex.GetType().Name
                    + " - "
                    + ex.Message);
                return false;
            }
            finally
            {
                if (data != null && accessed)
                {
                    try
                    {
                        data.ReleaseSelectionAccess();
                    }
                    catch
                    {
                    }
                }
            }
        }

        private bool TryFindRepairSourceClusterOrdinal(
            RepairHoleLoopCandidate candidate,
            Face2 sourceFace,
            List<FoldedRepairWallCluster> clusters,
            out int primaryFaceOrdinal,
            out string diagnostic)
        {
            primaryFaceOrdinal = -1;
            diagnostic = "";
            if (candidate?.Edges == null || clusters == null || clusters.Count == 0)
            {
                diagnostic = "candidate/cluster trống";
                return false;
            }

            int bestScore = 0;
            FoldedRepairWallCluster bestCluster = null;
            bool tied = false;

            foreach (FoldedRepairWallCluster cluster in clusters)
            {
                int score = 0;
                foreach (Edge candidateEdge in candidate.Edges)
                {
                    if (candidateEdge == null)
                    {
                        continue;
                    }

                    Array adjacent = null;
                    try
                    {
                        adjacent = candidateEdge.GetTwoAdjacentFaces2() as Array;
                    }
                    catch
                    {
                    }

                    foreach (Face2 wallFace in cluster.WallFaces)
                    {
                        if (adjacent != null)
                        {
                            foreach (object obj in adjacent)
                            {
                                if (obj is Face2 adjacentFace
                                    && AreSameEntities(adjacentFace, wallFace))
                                {
                                    score += 8;
                                }
                            }
                        }

                        foreach (Edge wallEdge in GetRepairFaceEdges(wallFace))
                        {
                            if (AreSameEntities(candidateEdge, wallEdge))
                            {
                                score += 4;
                            }
                        }
                    }
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    bestCluster = cluster;
                    tied = false;
                }
                else if (score > 0 && score == bestScore)
                {
                    tied = true;
                }
            }

            if (bestCluster != null && bestScore > 0 && !tied)
            {
                primaryFaceOrdinal = bestCluster.PrimaryFaceOrdinal;
                diagnostic = "topology score="
                    + bestScore.ToString(CultureInfo.InvariantCulture);
                return primaryFaceOrdinal >= 0;
            }

            // Same-state geometric fallback: while FlatPattern is active the
            // candidate loop and source feature clusters live in the same body, so
            // center distance is safe here (unlike comparing flat and folded global
            // coordinates).  Require a unique nearest cluster inside a tight window.
            if (sourceFace != null && IsPoint(candidate.FallbackCenter))
            {
                List<Tuple<FoldedRepairWallCluster, double>> distances =
                    new List<Tuple<FoldedRepairWallCluster, double>>();

                foreach (FoldedRepairWallCluster cluster in clusters)
                {
                    List<Edge> edges = GetRepairClusterBoundaryEdgesOnFace(
                        cluster,
                        sourceFace);
                    if (edges.Count == 0)
                    {
                        continue;
                    }

                    double[] center = GetRepairEdgesAveragePoint(edges);
                    if (!IsPoint(center))
                    {
                        continue;
                    }

                    distances.Add(Tuple.Create(
                        cluster,
                        Distance(center, candidate.FallbackCenter)));
                }

                distances = distances
                    .OrderBy(item => item.Item2)
                    .ToList();

                if (distances.Count > 0)
                {
                    double bestDistance = distances[0].Item2;
                    double secondDistance = distances.Count > 1
                        ? distances[1].Item2
                        : double.MaxValue;
                    double toleranceM = Math.Max(
                        0.0015,
                        candidate.EquivalentDiameterM * 0.75);

                    if (bestDistance <= toleranceM
                        && (secondDistance == double.MaxValue
                            || secondDistance - bestDistance >= Math.Max(0.00025, toleranceM * 0.20)))
                    {
                        primaryFaceOrdinal = distances[0].Item1.PrimaryFaceOrdinal;
                        diagnostic = "same-state center distance="
                            + (bestDistance * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                            + "mm";
                        return primaryFaceOrdinal >= 0;
                    }
                }
            }

            diagnostic = tied
                ? "topology match bị trùng"
                : "không match được source instance";
            return false;
        }

        private bool TryCaptureRepairCandidateFeatureHints(
            Face2 sourceFace,
            RepairHoleGroup group,
            out List<FoldedRepairFeatureHint> hints,
            out string error)
        {
            hints = new List<FoldedRepairFeatureHint>();
            error = "";

            if (sourceFace == null || group?.Candidates == null || group.Candidates.Count == 0)
            {
                error = "Không có candidate để xác định source feature.";
                return false;
            }

            ModelDoc2 model = swApp?.ActiveDoc as ModelDoc2;
            if (model == null)
            {
                error = "Không có model đang active để map Repair Hole.";
                return false;
            }

            foreach (RepairHoleLoopCandidate candidate in group.Candidates)
            {
                Dictionary<string, int> nameScores =
                    new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, string> nameTypes =
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, Feature> nameFeatures =
                    new Dictionary<string, Feature>(StringComparer.OrdinalIgnoreCase);

                if (candidate?.Edges != null)
                {
                    foreach (Edge edge in candidate.Edges)
                    {
                        if (edge == null)
                        {
                            continue;
                        }

                        Array adjacent = null;
                        try
                        {
                            adjacent = edge.GetTwoAdjacentFaces2() as Array;
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine(
                                "[RH FEATURE MAP] GetTwoAdjacentFaces2 failed. loop="
                                + candidate.Index.ToString(CultureInfo.InvariantCulture)
                                + ", "
                                + ex.Message);
                        }

                        if (adjacent == null)
                        {
                            continue;
                        }

                        foreach (object obj in adjacent)
                        {
                            if (!(obj is Face2 face))
                            {
                                continue;
                            }

                            Feature feature = null;
                            try
                            {
                                feature = face.GetFeature() as Feature;
                            }
                            catch
                            {
                            }

                            if (feature == null)
                            {
                                continue;
                            }

                            string featureName = SafeFeatureName(feature);
                            string featureType = "";
                            try
                            {
                                featureType = feature.GetTypeName2() ?? "";
                            }
                            catch
                            {
                            }

                            if (string.IsNullOrWhiteSpace(featureName)
                                || string.Equals(featureType, "FlatPattern", StringComparison.OrdinalIgnoreCase)
                                || featureName.IndexOf("RH-F", StringComparison.OrdinalIgnoreCase) >= 0
                                || featureName.IndexOf("RH-P", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                continue;
                            }

                            if (!nameScores.ContainsKey(featureName))
                            {
                                nameScores[featureName] = 0;
                            }

                            nameScores[featureName]++;
                            nameTypes[featureName] = featureType;
                            nameFeatures[featureName] = feature;
                        }
                    }
                }

                if (nameScores.Count == 0)
                {
                    error = "Không xác định được feature tạo lỗ cho loop #"
                        + ((candidate == null)
                            ? "?"
                            : candidate.Index.ToString(CultureInfo.InvariantCulture))
                        + ".";
                    return false;
                }

                string selectedName = nameScores.Keys
                    .OrderByDescending(name =>
                        nameScores[name] * 1000
                        + GetRepairFeatureTypePriority(
                            nameTypes.ContainsKey(name) ? nameTypes[name] : ""))
                    .ThenBy(name => name, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();

                string selectedType = selectedName != null && nameTypes.ContainsKey(selectedName)
                    ? nameTypes[selectedName]
                    : "";
                Feature selectedFeature = selectedName != null && nameFeatures.ContainsKey(selectedName)
                    ? nameFeatures[selectedName]
                    : null;

                if (selectedFeature == null)
                {
                    error = "Không lấy được object source feature '"
                        + (selectedName ?? "")
                        + "' cho loop #"
                        + candidate.Index.ToString(CultureInfo.InvariantCulture)
                        + ".";
                    return false;
                }

                string seedFeatureName = "";
                double seedDiameterM = 0.0;
                int patternInstanceCount = -1;
                bool isPattern = selectedType.IndexOf(
                    "Pattern",
                    StringComparison.OrdinalIgnoreCase) >= 0;

                if (isPattern)
                {
                    if (!TryGetRepairPatternSeedHoleInfo(
                            model,
                            selectedFeature,
                            candidate.EquivalentDiameterM,
                            out Feature seedFeature,
                            out seedDiameterM,
                            out patternInstanceCount))
                    {
                        error = "Không đọc được lỗ mồi Hole Wizard của pattern '"
                            + selectedName
                            + "'.";
                        return false;
                    }

                    seedFeatureName = SafeFeatureName(seedFeature);

                    // The seed diameter is the family key requested by the Repair
                    // logic.  It must agree with the measured candidate size before
                    // we carry any instance identity into folded state.
                    double diameterDeltaMm = Math.Abs(
                        seedDiameterM * 1000.0
                        - candidate.EquivalentDiameterM * 1000.0);
                    if (diameterDeltaMm > 1.0)
                    {
                        error = "Kích thước lỗ mồi của pattern '"
                            + selectedName
                            + "' không khớp candidate loop #"
                            + candidate.Index.ToString(CultureInfo.InvariantCulture)
                            + ". Seed="
                            + (seedDiameterM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                            + " mm, candidate="
                            + (candidate.EquivalentDiameterM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                            + " mm.";
                        return false;
                    }
                }
                else if (selectedType.IndexOf(
                    "HoleWzd",
                    StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (TryGetRepairHoleWizardDiameter(
                            model,
                            selectedFeature,
                            candidate.EquivalentDiameterM,
                            out double directDiameterM))
                    {
                        seedFeatureName = selectedName;
                        seedDiameterM = directDiameterM;
                    }
                }

                List<FoldedRepairWallCluster> sourceClusters =
                    BuildRepairFeatureWallClusters(
                        selectedFeature,
                        selectedName,
                        selectedType);

                if (sourceClusters.Count == 0)
                {
                    error = "Không tìm được wall cluster của source feature '"
                        + selectedName
                        + "' khi FlatPattern đang active.";
                    return false;
                }

                if (!TryFindRepairSourceClusterOrdinal(
                        candidate,
                        sourceFace,
                        sourceClusters,
                        out int sourceClusterOrdinal,
                        out string instanceDiagnostic))
                {
                    error = "Không xác định được instance của feature '"
                        + selectedName
                        + "' cho loop #"
                        + candidate.Index.ToString(CultureInfo.InvariantCulture)
                        + ". "
                        + instanceDiagnostic
                        + ".";
                    return false;
                }

                FoldedRepairFeatureHint hint = new FoldedRepairFeatureHint
                {
                    SourceCandidate = candidate,
                    FeatureName = selectedName,
                    FeatureType = selectedType,
                    SeedFeatureName = seedFeatureName,
                    SeedDiameterM = seedDiameterM,
                    PatternInstanceCount = patternInstanceCount,
                    SourceClusterOrdinal = sourceClusterOrdinal,
                    SourceClusterCount = sourceClusters.Count
                };
                hints.Add(hint);

                Debug.WriteLine(
                    "[RH FEATURE MAP] captured. loop="
                    + candidate.Index.ToString(CultureInfo.InvariantCulture)
                    + ", feature="
                    + selectedName
                    + ", type="
                    + selectedType
                    + ", seed="
                    + (string.IsNullOrWhiteSpace(seedFeatureName) ? "<none>" : seedFeatureName)
                    + ", seedDia="
                    + ((seedDiameterM > 1E-09)
                        ? (seedDiameterM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm"
                        : "n/a")
                    + ", sourceInstanceOrdinal="
                    + sourceClusterOrdinal.ToString(CultureInfo.InvariantCulture)
                    + "/"
                    + sourceClusters.Count.ToString(CultureInfo.InvariantCulture)
                    + ", instanceMap="
                    + instanceDiagnostic
                    + ", alternatives="
                    + string.Join(
                        " | ",
                        nameScores
                            .OrderByDescending(pair => pair.Value)
                            .Select(pair => pair.Key + ":" + pair.Value.ToString(CultureInfo.InvariantCulture))));
            }

            foreach (IGrouping<string, FoldedRepairFeatureHint> featureGroup in hints.GroupBy(
                hint => hint.FeatureName,
                StringComparer.OrdinalIgnoreCase))
            {
                List<FoldedRepairFeatureHint> featureHints = featureGroup.ToList();
                int distinctOrdinals = featureHints
                    .Select(hint => hint.SourceClusterOrdinal)
                    .Where(ordinal => ordinal >= 0)
                    .Distinct()
                    .Count();
                if (distinctOrdinals != featureHints.Count)
                {
                    error = "Source instance mapping của feature '"
                        + featureGroup.Key
                        + "' bị trùng. expected="
                        + featureHints.Count.ToString(CultureInfo.InvariantCulture)
                        + ", unique="
                        + distinctOrdinals.ToString(CultureInfo.InvariantCulture)
                        + ".";
                    return false;
                }
            }

            return hints.Count == group.Candidates.Count;
        }

        private List<Edge> GetRepairFaceEdges(Face2 face)
        {
            List<Edge> edges = new List<Edge>();
            if (face == null)
            {
                return edges;
            }

            try
            {
                if (face.GetEdges() is Array array)
                {
                    foreach (object obj in array)
                    {
                        if (obj is Edge edge)
                        {
                            AddUniqueRepairEdge(edges, edge);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[RH FOLDED MAP] Face.GetEdges failed: " + ex.Message);
            }

            return edges;
        }

        private bool RepairFacesShareEdge(Face2 first, Face2 second)
        {
            if (first == null || second == null)
            {
                return false;
            }

            List<Edge> firstEdges = GetRepairFaceEdges(first);
            List<Edge> secondEdges = GetRepairFaceEdges(second);

            foreach (Edge firstEdge in firstEdges)
            {
                if (secondEdges.Any(secondEdge => AreSameEntities(firstEdge, secondEdge)))
                {
                    return true;
                }
            }

            return false;
        }

        private string GetRepairFoldedSurfaceKind(Face2 face)
        {
            try
            {
                Surface surface = face?.GetSurface() as Surface;
                if (surface == null)
                {
                    return "Unknown";
                }

                if (surface.IsCylinder()) return "Cylinder";
                if (surface.IsCone()) return "Cone";
                if (surface.IsPlane()) return "Plane";
                if (surface.IsSphere()) return "Sphere";
                if (surface.IsTorus()) return "Torus";
                return "Other";
            }
            catch
            {
                return "Unknown";
            }
        }

        private bool TryGetRepairCylinderDiameter(Face2 face, out double diameterM)
        {
            diameterM = 0.0;
            if (face == null)
            {
                return false;
            }

            try
            {
                Surface surface = face.GetSurface() as Surface;
                if (surface == null || !surface.IsCylinder())
                {
                    return false;
                }

                object raw = surface.CylinderParams;
                if (raw is double[] values && values.Length >= 7)
                {
                    diameterM = Math.Abs(values[6]) * 2.0;
                    return diameterM > 1E-09;
                }

                if (raw is Array array && array.Length >= 7)
                {
                    double radius = Convert.ToDouble(
                        array.GetValue(6),
                        CultureInfo.InvariantCulture);
                    diameterM = Math.Abs(radius) * 2.0;
                    return diameterM > 1E-09;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[RH FOLDED MAP] CylinderParams failed: " + ex.Message);
            }

            return false;
        }

        private List<Face2> GetRepairFeatureWallFaceCandidates(Feature feature)
        {
            List<Face2> allFaces = GetFeatureFaces(feature);
            List<Face2> uniqueFaces = new List<Face2>();
            foreach (Face2 face in allFaces)
            {
                AddUniqueRepairFace(uniqueFaces, face);
            }

            List<double> curvedAreas = new List<double>();
            foreach (Face2 face in uniqueFaces)
            {
                string kind = GetRepairFoldedSurfaceKind(face);
                if (kind == "Cylinder" || kind == "Cone")
                {
                    double area = SafeRepairFaceArea(face);
                    if (area > 1E-12)
                    {
                        curvedAreas.Add(area);
                    }
                }
            }

            double medianCurvedArea = 0.0;
            if (curvedAreas.Count > 0)
            {
                List<double> sorted = curvedAreas.OrderBy(value => value).ToList();
                medianCurvedArea = sorted[sorted.Count / 2];
            }

            List<Face2> result = new List<Face2>();
            string expectedOwnerName = SafeFeatureName(feature);

            foreach (Face2 face in uniqueFaces)
            {
                string kind = GetRepairFoldedSurfaceKind(face);
                double area = SafeRepairFaceArea(face);
                bool accept = false;
                string owningFeatureName = "";
                try
                {
                    owningFeatureName = SafeFeatureName(face.GetFeature() as Feature);
                }
                catch
                {
                }

                bool sameOwningFeature = string.IsNullOrWhiteSpace(owningFeatureName)
                    || string.Equals(
                        owningFeatureName,
                        expectedOwnerName,
                        StringComparison.OrdinalIgnoreCase);

                if (!sameOwningFeature)
                {
                    accept = false;
                }
                else if (kind == "Cylinder" || kind == "Cone")
                {
                    accept = true;
                }
                else if (kind == "Plane")
                {
                    // Small planar faces can be slot walls.  Large planar faces are
                    // normally the sheet face and must not connect all holes into one
                    // cluster.
                    accept = medianCurvedArea > 1E-12
                        && area <= medianCurvedArea * 12.0;
                }
                else if (kind != "Unknown")
                {
                    accept = medianCurvedArea <= 1E-12
                        || area <= medianCurvedArea * 12.0;
                }

                Debug.WriteLine(
                    "[RH FOLDED MAP] feature face. feature="
                    + SafeFeatureName(feature)
                    + ", surface="
                    + kind
                    + ", area="
                    + area.ToString("0.########", CultureInfo.InvariantCulture)
                    + ", owner="
                    + owningFeatureName
                    + ", sameOwner="
                    + sameOwningFeature
                    + ", accepted="
                    + accept);

                if (accept)
                {
                    AddUniqueRepairFace(result, face);
                }
            }

            // For a simple circular cut the list above always contains the
            // cylinder(s).  If a legacy feature reports no analytical curved face,
            // keep the small feature-created faces instead of silently continuing
            // with an empty set.
            if (result.Count == 0 && uniqueFaces.Count > 0)
            {
                double minArea = uniqueFaces
                    .Select(SafeRepairFaceArea)
                    .Where(area => area > 1E-12)
                    .DefaultIfEmpty(0.0)
                    .Min();

                if (minArea > 1E-12)
                {
                    foreach (Face2 face in uniqueFaces)
                    {
                        string owningFeatureName = "";
                        try
                        {
                            owningFeatureName = SafeFeatureName(face.GetFeature() as Feature);
                        }
                        catch
                        {
                        }

                        bool sameOwningFeature = string.IsNullOrWhiteSpace(owningFeatureName)
                            || string.Equals(
                                owningFeatureName,
                                expectedOwnerName,
                                StringComparison.OrdinalIgnoreCase);

                        if (sameOwningFeature
                            && SafeRepairFaceArea(face) <= minArea * 12.0)
                        {
                            AddUniqueRepairFace(result, face);
                        }
                    }
                }
            }

            return result;
        }

        private List<FoldedRepairWallCluster> BuildRepairFeatureWallClusters(
            Feature feature,
            string featureName,
            string featureType)
        {
            List<FoldedRepairWallCluster> clusters =
                new List<FoldedRepairWallCluster>();
            List<Face2> faces = GetRepairFeatureWallFaceCandidates(feature);
            HashSet<int> visited = new HashSet<int>();

            for (int i = 0; i < faces.Count; i++)
            {
                if (visited.Contains(i))
                {
                    continue;
                }

                FoldedRepairWallCluster cluster = new FoldedRepairWallCluster
                {
                    FeatureName = featureName,
                    FeatureType = featureType,
                    PrimaryFaceOrdinal = i
                };

                Queue<int> queue = new Queue<int>();
                queue.Enqueue(i);
                visited.Add(i);

                while (queue.Count > 0)
                {
                    int currentIndex = queue.Dequeue();
                    Face2 current = faces[currentIndex];
                    AddUniqueRepairFace(cluster.WallFaces, current);

                    for (int j = 0; j < faces.Count; j++)
                    {
                        if (visited.Contains(j))
                        {
                            continue;
                        }

                        if (RepairFacesShareEdge(current, faces[j]))
                        {
                            visited.Add(j);
                            queue.Enqueue(j);
                        }
                    }
                }

                List<double> diameters = new List<double>();
                foreach (Face2 face in cluster.WallFaces)
                {
                    if (TryGetRepairCylinderDiameter(face, out double diameterM))
                    {
                        diameters.Add(diameterM);
                    }
                }

                if (diameters.Count > 0)
                {
                    cluster.CylinderDiameterM = diameters.Average();
                }

                clusters.Add(cluster);
            }

            return clusters;
        }

        private List<Face2> GetRepairClusterPlanarBoundaryFaces(
            FoldedRepairWallCluster cluster)
        {
            // First use real topological adjacency.  Hole Wizard faces obtained
            // from Feature.GetFaces() do not always expose the later sheet face
            // through Edge.GetTwoAdjacentFaces2 after FlatPattern is suppressed,
            // so a geometric body fallback is required before rejecting the
            // cluster.
            List<Face2> direct = GetRepairClusterPlanarBoundaryFacesDirect(cluster);
            if (direct.Count > 0)
            {
                return direct;
            }

            List<Face2> fallback = GetRepairClusterPlanarBoundaryFacesFromBody(cluster);
            if (fallback.Count > 0)
            {
                Debug.WriteLine(
                    "[RH FOLDED MAP] body fallback planar boundary="
                    + fallback.Count.ToString(CultureInfo.InvariantCulture)
                    + ", feature="
                    + (cluster?.FeatureName ?? ""));
            }
            else
            {
                Debug.WriteLine(
                    "[RH FOLDED MAP] body fallback planar boundary=0, feature="
                    + (cluster?.FeatureName ?? ""));
            }

            return fallback;
        }

        private List<Face2> GetRepairClusterPlanarBoundaryFacesDirect(
            FoldedRepairWallCluster cluster)
        {
            List<Face2> planarFaces = new List<Face2>();
            if (cluster?.WallFaces == null)
            {
                return planarFaces;
            }

            foreach (Face2 wallFace in cluster.WallFaces)
            {
                foreach (Edge edge in GetRepairFaceEdges(wallFace))
                {
                    Array adjacent = null;
                    try
                    {
                        adjacent = edge.GetTwoAdjacentFaces2() as Array;
                    }
                    catch
                    {
                    }

                    if (adjacent == null)
                    {
                        continue;
                    }

                    foreach (object obj in adjacent)
                    {
                        if (!(obj is Face2 adjacentFace))
                        {
                            continue;
                        }

                        if (cluster.WallFaces.Any(
                                wall => AreSameEntities(wall, adjacentFace)))
                        {
                            continue;
                        }

                        if (IsPlanarFace(adjacentFace))
                        {
                            AddUniqueRepairFace(planarFaces, adjacentFace);
                        }
                    }
                }
            }

            return planarFaces;
        }

        private List<Body2> GetRepairClusterBodies(
            FoldedRepairWallCluster cluster)
        {
            List<Body2> bodies = new List<Body2>();
            if (cluster?.WallFaces == null)
            {
                return bodies;
            }

            foreach (Face2 wallFace in cluster.WallFaces)
            {
                Body2 body = null;
                try
                {
                    body = wallFace?.GetBody() as Body2;
                }
                catch
                {
                }

                if (body == null)
                {
                    continue;
                }

                bool duplicate = bodies.Any(existing =>
                    ReferenceEquals(existing, body)
                    || IsSameComObject(existing, body));
                if (!duplicate)
                {
                    bodies.Add(body);
                }
            }

            return bodies;
        }

        private List<Face2> GetRepairClusterPlanarBoundaryFacesFromBody(
            FoldedRepairWallCluster cluster)
        {
            List<Face2> result = new List<Face2>();
            if (cluster?.WallFaces == null || cluster.WallFaces.Count == 0)
            {
                return result;
            }

            List<Body2> bodies = GetRepairClusterBodies(cluster);
            Debug.WriteLine(
                "[RH FOLDED MAP] body fallback scan. feature="
                + (cluster.FeatureName ?? "")
                + ", bodies="
                + bodies.Count.ToString(CultureInfo.InvariantCulture));

            foreach (Body2 body in bodies)
            {
                object[] bodyFaces = null;
                try
                {
                    bodyFaces = body.GetFaces() as object[];
                }
                catch
                {
                }

                if (bodyFaces == null)
                {
                    try
                    {
                        if (body.GetFaces() is Array faceArray)
                        {
                            bodyFaces = faceArray.Cast<object>().ToArray();
                        }
                    }
                    catch
                    {
                    }
                }

                if (bodyFaces == null)
                {
                    continue;
                }

                foreach (object obj in bodyFaces)
                {
                    if (!(obj is Face2 planarFace) || !IsPlanarFace(planarFace))
                    {
                        continue;
                    }

                    if (cluster.WallFaces.Any(
                            wall => AreSameEntities(wall, planarFace)))
                    {
                        continue;
                    }

                    int matchedEdges = 0;
                    foreach (Face2 wallFace in cluster.WallFaces)
                    {
                        foreach (Edge wallEdge in GetRepairFaceEdges(wallFace))
                        {
                            if (RepairEdgeGeometricallyTouchesPlanarFace(
                                    wallEdge,
                                    planarFace))
                            {
                                matchedEdges++;
                            }
                        }
                    }

                    if (matchedEdges <= 0)
                    {
                        continue;
                    }

                    AddUniqueRepairFace(result, planarFace);
                    Debug.WriteLine(
                        "[RH FOLDED MAP] body fallback planar match. feature="
                        + (cluster.FeatureName ?? "")
                        + ", matchedEdges="
                        + matchedEdges.ToString(CultureInfo.InvariantCulture)
                        + ", area="
                        + SafeRepairFaceArea(planarFace).ToString(
                            "0.########",
                            CultureInfo.InvariantCulture));
                }
            }

            return result;
        }

        private bool RepairEdgeGeometricallyTouchesPlanarFace(
            Edge edge,
            Face2 planarFace)
        {
            if (edge == null || planarFace == null)
            {
                return false;
            }

            FacePlaneFrame frame = CreateFacePlaneFrame(planarFace);
            if (frame == null)
            {
                return false;
            }

            List<double[]> probes = GetRepairEdgeProbePoints(edge);
            if (probes.Count == 0)
            {
                return false;
            }

            // Geometry is expressed in metres.  0.05 mm is loose enough for
            // rebuilt sheet-metal topology while still much smaller than the
            // hole sizes handled by Repair Hole.
            const double planeToleranceM = 0.00005;
            const double faceToleranceM = 0.00008;

            int coplanarCount = 0;
            int onTrimCount = 0;
            foreach (double[] point in probes)
            {
                if (!IsPoint(point))
                {
                    continue;
                }

                double planeDistance = Math.Abs(
                    Dot(Subtract(point, frame.Origin), frame.Normal));
                if (planeDistance > planeToleranceM)
                {
                    continue;
                }

                coplanarCount++;

                double[] closest = null;
                try
                {
                    closest = planarFace.GetClosestPointOn(
                        point[0],
                        point[1],
                        point[2]) as double[];
                }
                catch
                {
                }

                if (closest != null
                    && closest.Length >= 3
                    && Distance(
                        point,
                        new double[3]
                        {
                            closest[0],
                            closest[1],
                            closest[2]
                        }) <= faceToleranceM)
                {
                    onTrimCount++;
                }
            }

            // A circular boundary supplies several probe points.  Requiring at
            // least two points on the trimmed planar face prevents an unrelated
            // coplanar sheet face from being accepted merely because its infinite
            // plane coincides with the hole edge.
            int required = probes.Count >= 3 ? 2 : 1;
            return coplanarCount >= required && onTrimCount >= required;
        }

        private List<double[]> GetRepairEdgeProbePoints(Edge edge)
        {
            List<double[]> points = new List<double[]>();
            if (edge == null)
            {
                return points;
            }

            try
            {
                double[] start = (edge.GetStartVertex() as Vertex)?.GetPoint() as double[];
                double[] end = (edge.GetEndVertex() as Vertex)?.GetPoint() as double[];
                if (IsPoint(start))
                {
                    points.Add(new double[3] { start[0], start[1], start[2] });
                }
                if (IsPoint(end))
                {
                    points.Add(new double[3] { end[0], end[1], end[2] });
                }
            }
            catch
            {
            }

            try
            {
                Curve curve = edge.GetCurve() as Curve;
                CurveParamData param = edge.GetCurveParams3();
                if (curve != null && param != null)
                {
                    double u0 = param.UMinValue;
                    double u1 = param.UMaxValue;
                    if (Math.Abs(u1 - u0) > 1E-12)
                    {
                        double[] fractions = { 0.125, 0.375, 0.625, 0.875 };
                        foreach (double fraction in fractions)
                        {
                            try
                            {
                                double u = u0 + (u1 - u0) * fraction;
                                double[] value = curve.Evaluate(u) as double[];
                                if (IsPoint(value))
                                {
                                    points.Add(new double[3]
                                    {
                                        value[0], value[1], value[2]
                                    });
                                }
                            }
                            catch
                            {
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            // Degenerate/closed analytical edges can report null start/end
            // vertices.  Reuse the existing sampler only as a last resort.
            if (points.Count == 0)
            {
                try
                {
                    points.AddRange(
                        SampleRepairEdge(edge, 8)
                            .Where(IsPoint)
                            .Take(8));
                }
                catch
                {
                }
            }

            return points;
        }

        private List<Edge> GetRepairClusterBoundaryEdgesOnFace(
            FoldedRepairWallCluster cluster,
            Face2 planarFace)
        {
            List<Edge> edges = GetRepairClusterBoundaryEdgesOnFaceDirect(
                cluster,
                planarFace);
            if (edges.Count > 0)
            {
                return edges;
            }

            if (cluster?.WallFaces == null || planarFace == null)
            {
                return edges;
            }

            foreach (Face2 wallFace in cluster.WallFaces)
            {
                foreach (Edge edge in GetRepairFaceEdges(wallFace))
                {
                    if (RepairEdgeGeometricallyTouchesPlanarFace(
                            edge,
                            planarFace))
                    {
                        AddUniqueRepairEdge(edges, edge);
                    }
                }
            }

            if (edges.Count > 0)
            {
                Debug.WriteLine(
                    "[RH FOLDED MAP] boundary edge geometry fallback. feature="
                    + (cluster.FeatureName ?? "")
                    + ", edges="
                    + edges.Count.ToString(CultureInfo.InvariantCulture));
            }

            return edges;
        }

        private List<Edge> GetRepairClusterBoundaryEdgesOnFaceDirect(
            FoldedRepairWallCluster cluster,
            Face2 planarFace)
        {
            List<Edge> edges = new List<Edge>();
            if (cluster?.WallFaces == null || planarFace == null)
            {
                return edges;
            }

            foreach (Face2 wallFace in cluster.WallFaces)
            {
                foreach (Edge edge in GetRepairFaceEdges(wallFace))
                {
                    Array adjacent = null;
                    try
                    {
                        adjacent = edge.GetTwoAdjacentFaces2() as Array;
                    }
                    catch
                    {
                    }

                    if (adjacent == null)
                    {
                        continue;
                    }

                    bool touchesTargetFace = false;
                    foreach (object obj in adjacent)
                    {
                        if (obj is Face2 adjacentFace
                            && AreSameEntities(adjacentFace, planarFace))
                        {
                            touchesTargetFace = true;
                            break;
                        }
                    }

                    if (touchesTargetFace)
                    {
                        AddUniqueRepairEdge(edges, edge);
                    }
                }
            }

            return edges;
        }

        private double[] GetRepairEdgesAveragePoint(List<Edge> edges)
        {
            if (edges == null || edges.Count == 0)
            {
                return null;
            }

            List<double[]> points = new List<double[]>();
            foreach (Edge edge in edges)
            {
                List<double[]> sampled = SampleRepairEdge(edge, 24);
                if (sampled != null)
                {
                    points.AddRange(sampled.Where(IsPoint));
                }
            }

            if (points.Count == 0)
            {
                return null;
            }

            return new double[3]
            {
                points.Average(point => point[0]),
                points.Average(point => point[1]),
                points.Average(point => point[2])
            };
        }

        private void AddRepairPlanarFaceScore(
            List<FoldedRepairPlanarFaceScore> scores,
            Face2 face)
        {
            if (scores == null || face == null)
            {
                return;
            }

            FoldedRepairPlanarFaceScore existing = scores.FirstOrDefault(
                score => AreSameEntities(score.Face, face));
            if (existing == null)
            {
                scores.Add(new FoldedRepairPlanarFaceScore
                {
                    Face = face,
                    ClusterCount = 1,
                    Area = SafeRepairFaceArea(face)
                });
            }
            else
            {
                existing.ClusterCount++;
                existing.Area = Math.Max(existing.Area, SafeRepairFaceArea(face));
            }
        }

        private bool TryCollectFoldedRepairGeometryByFeature(
            ModelDoc2 model,
            RepairHoleGroup sourceGroup,
            List<FoldedRepairFeatureHint> hints,
            out List<FoldedRepairCandidateGeometry> geometries,
            out List<Face2> allWallFaces,
            out Dictionary<Face2, int> faceToLoopIndex,
            out Face2 foldedPlanarFace,
            out string error)
        {
            geometries = new List<FoldedRepairCandidateGeometry>();
            allWallFaces = new List<Face2>();
            faceToLoopIndex = new Dictionary<Face2, int>();
            foldedPlanarFace = null;
            error = "";

            if (model == null
                || sourceGroup?.Candidates == null
                || hints == null
                || hints.Count != sourceGroup.Candidates.Count)
            {
                error = "Dữ liệu source-feature mapping không hợp lệ.";
                return false;
            }

            List<FoldedRepairFeatureBucket> buckets = new List<FoldedRepairFeatureBucket>();

            foreach (IGrouping<string, FoldedRepairFeatureHint> group in hints.GroupBy(
                hint => hint.FeatureName,
                StringComparer.OrdinalIgnoreCase))
            {
                string featureName = group.Key;
                List<FoldedRepairFeatureHint> featureHints = group
                    .OrderBy(hint => hint.SourceCandidate.Index)
                    .ToList();
                string featureType = featureHints
                    .Select(hint => hint.FeatureType)
                    .FirstOrDefault(type => !string.IsNullOrWhiteSpace(type))
                    ?? "";

                Feature feature = FindFeatureByName(model, featureName);
                if (feature == null)
                {
                    error = "Không tìm thấy source feature '"
                        + featureName
                        + "' sau khi suppress FlatPattern.";
                    return false;
                }

                List<FoldedRepairWallCluster> rawClusters =
                    BuildRepairFeatureWallClusters(
                        feature,
                        featureName,
                        featureType);
                List<FoldedRepairWallCluster> clusters = rawClusters.ToList();

                int rawClusterCount = rawClusters.Count;
                int expected = featureHints.Count;
                double candidateDiameterMm = featureHints
                    .Average(hint => hint.SourceCandidate.EquivalentDiameterM * 1000.0);
                List<double> seedDiameters = featureHints
                    .Where(hint => hint.SeedDiameterM > 1E-09)
                    .Select(hint => hint.SeedDiameterM)
                    .ToList();
                double familyDiameterM = seedDiameters.Count > 0
                    ? seedDiameters.Average()
                    : candidateDiameterMm / 1000.0;
                double familyDiameterMm = familyDiameterM * 1000.0;

                Debug.WriteLine(
                    "[RH FOLDED MAP] feature="
                    + featureName
                    + ", type="
                    + featureType
                    + ", expectedCandidates="
                    + expected.ToString(CultureInfo.InvariantCulture)
                    + ", rawClusters="
                    + rawClusterCount.ToString(CultureInfo.InvariantCulture)
                    + ", wallClusters="
                    + clusters.Count.ToString(CultureInfo.InvariantCulture)
                    + ", seedDia="
                    + familyDiameterMm.ToString("0.###", CultureInfo.InvariantCulture)
                    + "mm, measuredEqDia="
                    + candidateDiameterMm.ToString("0.###", CultureInfo.InvariantCulture)
                    + "mm");

                for (int clusterIndex = 0; clusterIndex < rawClusters.Count; clusterIndex++)
                {
                    FoldedRepairWallCluster cluster = rawClusters[clusterIndex];
                    Debug.WriteLine(
                        "[RH FOLDED MAP]   cluster="
                        + (clusterIndex + 1).ToString(CultureInfo.InvariantCulture)
                        + ", primaryOrdinal="
                        + cluster.PrimaryFaceOrdinal.ToString(CultureInfo.InvariantCulture)
                        + ", wallFaces="
                        + cluster.WallFaces.Count.ToString(CultureInfo.InvariantCulture)
                        + ", cylinderDia="
                        + ((cluster.CylinderDiameterM > 1E-09)
                            ? (cluster.CylinderDiameterM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "mm"
                            : "n/a")
                        + ", planarBoundaries="
                        + GetRepairClusterPlanarBoundaryFaces(cluster).Count.ToString(CultureInfo.InvariantCulture));
                }

                bool usedSourceOrdinals = false;
                bool canUseSourceOrdinals = featureHints.All(hint =>
                    hint.SourceClusterOrdinal >= 0
                    && hint.SourceClusterCount > 0
                    && hint.SourceClusterCount == rawClusterCount);

                if (canUseSourceOrdinals)
                {
                    Dictionary<int, FoldedRepairWallCluster> byOrdinal =
                        new Dictionary<int, FoldedRepairWallCluster>();
                    bool duplicateOrdinal = false;
                    foreach (FoldedRepairWallCluster cluster in rawClusters)
                    {
                        if (cluster.PrimaryFaceOrdinal < 0)
                        {
                            continue;
                        }
                        if (byOrdinal.ContainsKey(cluster.PrimaryFaceOrdinal))
                        {
                            duplicateOrdinal = true;
                            break;
                        }
                        byOrdinal[cluster.PrimaryFaceOrdinal] = cluster;
                    }

                    List<FoldedRepairWallCluster> mapped =
                        new List<FoldedRepairWallCluster>();
                    bool mapValid = !duplicateOrdinal;
                    HashSet<int> consumedOrdinals = new HashSet<int>();

                    foreach (FoldedRepairFeatureHint hint in featureHints)
                    {
                        if (!mapValid
                            || !byOrdinal.TryGetValue(
                                hint.SourceClusterOrdinal,
                                out FoldedRepairWallCluster mappedCluster)
                            || !consumedOrdinals.Add(hint.SourceClusterOrdinal))
                        {
                            mapValid = false;
                            break;
                        }

                        if (mappedCluster.CylinderDiameterM > 1E-09
                            && familyDiameterM > 1E-09
                            && Math.Abs(
                                mappedCluster.CylinderDiameterM
                                - familyDiameterM) > 0.00075)
                        {
                            Debug.WriteLine(
                                "[RH INSTANCE MAP] reject ordinal="
                                + hint.SourceClusterOrdinal.ToString(CultureInfo.InvariantCulture)
                                + ", loop="
                                + hint.SourceCandidate.Index.ToString(CultureInfo.InvariantCulture)
                                + ", seedDia="
                                + familyDiameterMm.ToString("0.###", CultureInfo.InvariantCulture)
                                + "mm, foldedDia="
                                + (mappedCluster.CylinderDiameterM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                                + "mm");
                            mapValid = false;
                            break;
                        }

                        if (GetRepairClusterPlanarBoundaryFaces(mappedCluster).Count == 0)
                        {
                            mapValid = false;
                            break;
                        }

                        mapped.Add(mappedCluster);
                        Debug.WriteLine(
                            "[RH INSTANCE MAP] loop="
                            + hint.SourceCandidate.Index.ToString(CultureInfo.InvariantCulture)
                            + " -> feature="
                            + featureName
                            + ", sourceOrdinal="
                            + hint.SourceClusterOrdinal.ToString(CultureInfo.InvariantCulture)
                            + ", foldedPrimaryOrdinal="
                            + mappedCluster.PrimaryFaceOrdinal.ToString(CultureInfo.InvariantCulture)
                            + ", seedDia="
                            + familyDiameterMm.ToString("0.###", CultureInfo.InvariantCulture)
                            + "mm");
                    }

                    if (mapValid && mapped.Count == expected)
                    {
                        clusters = mapped;
                        usedSourceOrdinals = true;
                        Debug.WriteLine(
                            "[RH INSTANCE MAP] feature="
                            + featureName
                            + " matched by seed diameter + source instance ordinal: "
                            + clusters.Count.ToString(CultureInfo.InvariantCulture)
                            + "/"
                            + expected.ToString(CultureInfo.InvariantCulture));
                    }
                }

                if (!usedSourceOrdinals && clusters.Count != expected)
                {
                    // Fallback for legacy/non-pattern sources: seed diameter is the
                    // family key.  This fallback is allowed only when it leaves an
                    // unambiguous number of clusters; it never chooses an arbitrary
                    // subset of a larger pattern.
                    List<FoldedRepairWallCluster> plausible = rawClusters
                        .Where(cluster =>
                            GetRepairClusterPlanarBoundaryFaces(cluster).Count > 0
                            && (cluster.CylinderDiameterM <= 1E-09
                                || Math.Abs(
                                    cluster.CylinderDiameterM
                                    - familyDiameterM) <= 0.00075))
                        .ToList();

                    if (plausible.Count == expected)
                    {
                        clusters = plausible;
                        Debug.WriteLine(
                            "[RH FOLDED MAP] feature="
                            + featureName
                            + " filtered by seed diameter -> "
                            + clusters.Count.ToString(CultureInfo.InvariantCulture)
                            + " cluster(s).");
                    }
                }

                if (clusters.Count == expected)
                {
                    List<FoldedRepairWallCluster> withoutBoundary = clusters
                        .Where(cluster => GetRepairClusterPlanarBoundaryFaces(cluster).Count == 0)
                        .ToList();
                    if (withoutBoundary.Count > 0)
                    {
                        error = "Folded mapping đã tìm được wall face nhưng không resolve được planar boundary cho feature '"
                            + featureName
                            + "'. Missing boundary="
                            + withoutBoundary.Count.ToString(CultureInfo.InvariantCulture)
                            + ".";
                        return false;
                    }
                }

                if (clusters.Count != expected)
                {
                    string ordinalText = string.Join(
                        ",",
                        featureHints.Select(hint =>
                            hint.SourceClusterOrdinal.ToString(CultureInfo.InvariantCulture)));
                    error = "Folded mapping không đủ/không duy nhất cho feature '"
                        + featureName
                        + "'. Cần "
                        + expected.ToString(CultureInfo.InvariantCulture)
                        + " lỗ nhưng feature có "
                        + rawClusterCount.ToString(CultureInfo.InvariantCulture)
                        + " cluster. Seed="
                        + familyDiameterMm.ToString("0.###", CultureInfo.InvariantCulture)
                        + " mm, source ordinals="
                        + ordinalText
                        + ".";
                    return false;
                }

                buckets.Add(new FoldedRepairFeatureBucket
                {
                    FeatureName = featureName,
                    FeatureType = featureType,
                    Hints = featureHints,
                    Clusters = clusters,
                    UsesSourceInstanceOrdinals = usedSourceOrdinals
                });
            }

            List<FoldedRepairPlanarFaceScore> faceScores =
                new List<FoldedRepairPlanarFaceScore>();
            foreach (FoldedRepairFeatureBucket bucket in buckets)
            {
                foreach (FoldedRepairWallCluster cluster in bucket.Clusters)
                {
                    List<Face2> clusterPlanarFaces =
                        GetRepairClusterPlanarBoundaryFaces(cluster);
                    foreach (Face2 planarFace in clusterPlanarFaces)
                    {
                        AddRepairPlanarFaceScore(faceScores, planarFace);
                    }
                }
            }

            int expectedTotal = sourceGroup.Candidates.Count;
            FoldedRepairPlanarFaceScore selectedFaceScore = faceScores
                .OrderByDescending(score => score.ClusterCount)
                .ThenByDescending(score => score.Area)
                .FirstOrDefault();

            if (selectedFaceScore == null
                || selectedFaceScore.Face == null
                || selectedFaceScore.ClusterCount < expectedTotal)
            {
                string scoreText = string.Join(
                    " | ",
                    faceScores.Select(score =>
                        score.ClusterCount.ToString(CultureInfo.InvariantCulture)
                        + "@"
                        + score.Area.ToString("0.######", CultureInfo.InvariantCulture)));
                error = "Không tìm được một mặt folded chung cho đủ "
                    + expectedTotal.ToString(CultureInfo.InvariantCulture)
                    + " lỗ. faceScores="
                    + scoreText;
                return false;
            }

            foldedPlanarFace = selectedFaceScore.Face;
            FacePlaneFrame foldedFrame = CreateFacePlaneFrame(foldedPlanarFace);
            if (foldedFrame == null)
            {
                error = "Không tạo được frame cho mặt folded đã map.";
                return false;
            }

            foreach (FoldedRepairFeatureBucket bucket in buckets)
            {
                List<FoldedRepairClusterPlacement> placements =
                    new List<FoldedRepairClusterPlacement>();

                foreach (FoldedRepairWallCluster cluster in bucket.Clusters)
                {
                    List<Edge> boundaryEdges =
                        GetRepairClusterBoundaryEdgesOnFace(
                            cluster,
                            foldedPlanarFace);
                    if (boundaryEdges.Count == 0)
                    {
                        error = "Cluster của feature '"
                            + bucket.FeatureName
                            + "' không có boundary edge trên mặt folded đã chọn.";
                        return false;
                    }

                    double[] center = GetRepairEdgesAveragePoint(boundaryEdges);
                    if (!IsPoint(center))
                    {
                        error = "Không tính được center folded cho feature '"
                            + bucket.FeatureName
                            + "'.";
                        return false;
                    }

                    double[] delta = Subtract(center, foldedFrame.Origin);
                    placements.Add(new FoldedRepairClusterPlacement
                    {
                        Cluster = cluster,
                        BoundaryEdges = boundaryEdges,
                        Center = center,
                        U = Dot(delta, foldedFrame.AxisU),
                        V = Dot(delta, foldedFrame.AxisV)
                    });
                }

                if (!bucket.UsesSourceInstanceOrdinals)
                {
                    placements = placements
                        .OrderBy(placement => placement.U)
                        .ThenBy(placement => placement.V)
                        .ToList();
                }
                else
                {
                    Debug.WriteLine(
                        "[RH INSTANCE MAP] preserve mapped cluster order for feature="
                        + bucket.FeatureName);
                }

                List<FoldedRepairFeatureHint> orderedHints = bucket.Hints
                    .OrderBy(hint => hint.SourceCandidate.Index)
                    .ToList();

                if (placements.Count != orderedHints.Count)
                {
                    error = "Số placement folded không khớp candidate của feature '"
                        + bucket.FeatureName
                        + "'.";
                    return false;
                }

                for (int i = 0; i < orderedHints.Count; i++)
                {
                    FoldedRepairFeatureHint hint = orderedHints[i];
                    FoldedRepairClusterPlacement placement = placements[i];
                    RepairHoleLoopCandidate sourceCandidate = hint.SourceCandidate;

                    RepairHoleLoopCandidate foldedCandidate =
                        new RepairHoleLoopCandidate
                        {
                            Index = sourceCandidate.Index,
                            Edges = placement.BoundaryEdges,
                            FallbackCenter = placement.Center,
                            Width = sourceCandidate.Width,
                            Height = sourceCandidate.Height,
                            PerimeterM = sourceCandidate.PerimeterM,
                            EquivalentDiameterM = sourceCandidate.EquivalentDiameterM,
                            MajorDirection = sourceCandidate.MajorDirection
                        };

                    FoldedRepairCandidateGeometry geometry =
                        new FoldedRepairCandidateGeometry
                        {
                            SourceCandidate = sourceCandidate,
                            FoldedCandidate = foldedCandidate,
                            WallFaces = placement.Cluster.WallFaces
                        };

                    geometries.Add(geometry);

                    foreach (Face2 wallFace in placement.Cluster.WallFaces)
                    {
                        if (!allWallFaces.Any(existing => AreSameEntities(existing, wallFace)))
                        {
                            allWallFaces.Add(wallFace);
                            faceToLoopIndex[wallFace] = sourceCandidate.Index;
                        }
                    }

                    Debug.WriteLine(
                        "[RH FOLDED MAP] matched. loop="
                        + sourceCandidate.Index.ToString(CultureInfo.InvariantCulture)
                        + " -> feature="
                        + bucket.FeatureName
                        + ", wallFaces="
                        + placement.Cluster.WallFaces.Count.ToString(CultureInfo.InvariantCulture)
                        + ", boundaryEdges="
                        + placement.BoundaryEdges.Count.ToString(CultureInfo.InvariantCulture)
                        + ", centerMm="
                        + FormatRepairPoint(placement.Center));
                }
            }

            Debug.WriteLine(
                "[RH FOLDED MAP] TOTAL candidates="
                + geometries.Count.ToString(CultureInfo.InvariantCulture)
                + "/"
                + expectedTotal.ToString(CultureInfo.InvariantCulture)
                + ", wallFaces="
                + allWallFaces.Count.ToString(CultureInfo.InvariantCulture)
                + ", commonFaceScore="
                + selectedFaceScore.ClusterCount.ToString(CultureInfo.InvariantCulture));

            if (geometries.Count != expectedTotal || allWallFaces.Count == 0)
            {
                error = "Folded source-feature mapping chưa đủ candidate/wall face.";
                return false;
            }

            return true;
        }

        private double[] GetFoldedRepairDirection(
            RepairHoleLoopCandidate candidate,
            FacePlaneFrame frame)
        {
            if (candidate?.Edges != null)
            {
                double bestLength = -1.0;
                double[] bestDirection = null;

                foreach (Edge edge in candidate.Edges)
                {
                    if (TryGetEdgeGeometry(edge, out EdgeGeometry geometry)
                        && geometry != null
                        && geometry.Direction != null
                        && geometry.Length > bestLength)
                    {
                        double[] direction = Normalize(geometry.Direction);
                        if (direction != null && frame?.Normal != null)
                        {
                            direction = Normalize(Subtract(
                                direction,
                                Scale(frame.Normal, Dot(direction, frame.Normal))));
                        }

                        if (direction != null)
                        {
                            bestLength = geometry.Length;
                            bestDirection = direction;
                        }
                    }
                }

                if (bestDirection != null)
                {
                    return bestDirection;
                }
            }

            return Normalize(frame?.AxisU);
        }

        private double[] TryGetReferencePointCoordinates(Feature pointFeature)
        {
            if (pointFeature == null)
            {
                return null;
            }

            try
            {
                if (pointFeature.GetSpecificFeature2() is RefPoint refPoint
                    && refPoint.GetRefPoint() is MathPoint mathPoint
                    && mathPoint.ArrayData is double[] data
                    && IsPoint(data))
                {
                    return new double[3] { data[0], data[1], data[2] };
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine(
                    "[REPAIR HOLE] read RH-P coordinates failed. feature="
                    + SafeFeatureName(pointFeature)
                    + ", "
                    + ex.Message);
            }

            return null;
        }

        private bool TryDeleteAndPatchRepairFacesCurrentState(
            ModelDoc2 model,
            IList<Face2> faces,
            Face2 sourceFace,
            Dictionary<Face2, int> faceToLoopIndex,
            out Feature deleteFaceFeature,
            out string error)
        {
            deleteFaceFeature = null;
            error = null;

            if (model == null || faces == null || faces.Count == 0)
            {
                error = "Không có mặt thành lỗ để Delete Face + Patch.";
                return false;
            }

            DumpDeleteFaceSelectionDiagnostics(
                model,
                faces,
                sourceFace,
                faceToLoopIndex);

            if (!TrySelectRepairFaces(model, faces))
            {
                error = "Không select đủ toàn bộ mặt thành lỗ trước Delete Face.";
                return false;
            }

            int beforeFeatureCount = GetFeatureCountSafe(model);
            bool ok = false;

            try
            {
                ok = model.Extension.InsertDeleteFace(
                    (int)swFaceDeleteOption_e.swFaceDelete_Patch);
                Debug.WriteLine(
                    "[REPAIR HOLE PATCH] InsertDeleteFace(Patch) returned="
                    + ok);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(
                    "[REPAIR HOLE PATCH] InsertDeleteFace(Patch) exception: "
                    + ex.GetType().Name
                    + " - "
                    + ex.Message);
            }

            if (!ok)
            {
                try
                {
                    ok = model.InsertDeleteFace2(1);
                    Debug.WriteLine(
                        "[REPAIR HOLE PATCH] InsertDeleteFace2(1) returned="
                        + ok);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine(
                        "[REPAIR HOLE PATCH] InsertDeleteFace2(1) exception: "
                        + ex.GetType().Name
                        + " - "
                        + ex.Message);
                }
            }

            if (!ok)
            {
                error = "SOLIDWORKS từ chối Delete Face + Patch.";
                return false;
            }

            try
            {
                model.EditRebuild3();
            }
            catch
            {
            }

            deleteFaceFeature = FindNewDeleteFaceFeature(
                model,
                beforeFeatureCount);

            if (deleteFaceFeature != null)
            {
                try
                {
                    deleteFaceFeature.Name = MakeUniqueFeatureName(
                        model,
                        "RH-Patch-DeleteFace");
                }
                catch
                {
                }
            }

            Debug.WriteLine(
                "[REPAIR HOLE PATCH] Delete Face + Patch success. feature="
                + ((deleteFaceFeature == null)
                    ? "<unknown>"
                    : SafeFeatureName(deleteFaceFeature)));

            return true;
        }

        private bool TryRepairRebuildHoleGroupFlatPatternOrdered(
            ModelDoc2 model,
            Face2 sourceFace,
            object facePersistReference,
            double[] wizardPickPoint,
            RepairHoleGroup selectedGroup,
            double repairDiameterM,
            double depthM,
            LooseSize targetLooseSize,
            MakeHoleOptions options,
            Feature flatPatternFeature,
            out int createdCount,
            out string message)
        {
            createdCount = 0;
            message = "";

            if (model == null
                || sourceFace == null
                || selectedGroup?.Candidates == null
                || selectedGroup.Candidates.Count == 0
                || flatPatternFeature == null)
            {
                message = "Dữ liệu FlatPattern Rebuild Repair không hợp lệ.";
                return false;
            }

            if (!TryCaptureRepairCandidateFeatureHints(
                    sourceFace,
                    selectedGroup,
                    out List<FoldedRepairFeatureHint> featureHints,
                    out string captureError))
            {
                message = captureError;
                return false;
            }

            TryGetFeatureSuppressedState(
                flatPatternFeature,
                out bool originallySuppressed);

            Debug.WriteLine(
                "[REPAIR HOLE FP] original state. feature="
                + SafeFeatureName(flatPatternFeature)
                + ", suppressed="
                + originallySuppressed);

            bool success = false;
            bool changedSuppression = false;
            Feature deleteFillBodiesFeature = null;
            Feature patchFeature = null;
            Feature holeWizardFeature = null;
            List<Feature> fillFeatures = new List<Feature>();
            List<Feature> pointFeatures = new List<Feature>();

            try
            {
                if (!originallySuppressed)
                {
                    if (!TrySetRepairFlatPatternSuppressed(
                            model,
                            flatPatternFeature,
                            suppress: true))
                    {
                        message = "Không suppress được FlatPattern để tạo feature theo đúng thứ tự.";
                        return false;
                    }

                    changedSuppression = true;
                }

                Debug.WriteLine(
                    "[REPAIR HOLE FP] FlatPattern is kept suppressed until RH-P -> DeleteFace -> HoleWizard are complete.");

                if (!TryCollectFoldedRepairGeometryByFeature(
                        model,
                        selectedGroup,
                        featureHints,
                        out List<FoldedRepairCandidateGeometry> geometries,
                        out List<Face2> wallFaces,
                        out Dictionary<Face2, int> wallFaceToLoopIndex,
                        out Face2 foldedPlanarFace,
                        out string foldedError))
                {
                    message = foldedError;
                    return false;
                }

                FacePlaneFrame foldedFrame =
                    CreateFacePlaneFrame(foldedPlanarFace);
                if (foldedFrame == null)
                {
                    message = "Không tạo được hệ tọa độ của mặt folded.";
                    return false;
                }

                object foldedFaceReference =
                    TryGetRepairEntityPersistentReference(
                        model,
                        foldedPlanarFace);

                List<double[]> centers = new List<double[]>();
                List<double[]> directions = new List<double[]>();

                // IMPORTANT TREE ORDER:
                // FlatPattern is already suppressed here. Fill Surface and RH-P are
                // created now, so they are placed before FlatPattern in the tree.
                PreserveRepairBoundaryEdges(geometries.Select(geometry => geometry.FoldedCandidate));
                foreach (FoldedRepairCandidateGeometry geometry in geometries)
                {
                    if (!TryCreateRepairFillSurfaceCenter(
                            model,
                            geometry.FoldedCandidate,
                            foldedFrame,
                            out Feature fillFeature,
                            out double[] center)
                        || fillFeature == null
                        || !IsPoint(center))
                    {
                        if (fillFeature != null)
                        {
                            fillFeatures.Add(fillFeature);
                        }
                        message = "Không tạo được mặt vá kín trên trạng thái folded cho vòng biên lỗ #"
                            + geometry.SourceCandidate.Index.ToString(CultureInfo.InvariantCulture)
                            + ".";
                        return false;
                    }

                    fillFeatures.Add(fillFeature);
                    centers.Add(center);
                    directions.Add(
                        GetFoldedRepairDirection(
                            geometry.FoldedCandidate,
                            foldedFrame));

                    Debug.WriteLine(
                        "[REPAIR HOLE FP] folded center ready. loop="
                        + geometry.SourceCandidate.Index.ToString(CultureInfo.InvariantCulture)
                        + ", centerMm="
                        + FormatRepairPoint(center));
                }

                pointFeatures =
                    TryCreateRepairReferencePoints(
                        model,
                        fillFeatures);

                bool pointsOk =
                    pointFeatures != null
                    && pointFeatures.Count == selectedGroup.Candidates.Count
                    && pointFeatures.All(point => point != null);

                if (!pointsOk)
                {
                    message = "Không tạo đủ RH-P point ở folded state.";
                    return false;
                }

                // Read the actual RH-P coordinates back. They are the authoritative
                // Hole Wizard positions from this point onward.
                centers.Clear();
                foreach (Feature pointFeature in pointFeatures)
                {
                    double[] point = TryGetReferencePointCoordinates(
                        pointFeature);
                    if (!IsPoint(point))
                    {
                        message = "Không đọc lại được tọa độ từ "
                            + SafeFeatureName(pointFeature)
                            + ".";
                        return false;
                    }

                    centers.Add(point);
                }

                Debug.WriteLine(
                    "[REPAIR HOLE FP] RH-P created BEFORE Delete Face. points="
                    + pointFeatures.Count.ToString(CultureInfo.InvariantCulture));

                deleteFillBodiesFeature =
                    TryInsertDeleteBodyForRepairFillSurfaces(
                        model,
                        fillFeatures);

                if (deleteFillBodiesFeature == null)
                {
                    message = "Không tạo được RH-DelSurf trước Delete Face.";
                    return false;
                }

                try
                {
                    model.EditRebuild3();
                }
                catch
                {
                }

                Debug.WriteLine(
                    "[REPAIR HOLE FP] BEGIN Delete Face AFTER RH-P creation.");

                if (!TryDeleteAndPatchRepairFacesCurrentState(
                        model,
                        wallFaces,
                        foldedPlanarFace,
                        wallFaceToLoopIndex,
                        out patchFeature,
                        out string patchError))
                {
                    message = patchError;
                    return false;
                }

                Face2 currentFoldedFace = null;
                if (foldedFaceReference != null)
                {
                    currentFoldedFace =
                        TryRestoreRepairEntity(
                            model,
                            foldedFaceReference) as Face2;
                }

                if (currentFoldedFace == null
                    || !IsPlanarFace(currentFoldedFace))
                {
                    currentFoldedFace =
                        FindMatchingPlanarFace(
                            model,
                            foldedFrame);
                }

                if (currentFoldedFace == null
                    || !IsPlanarFace(currentFoldedFace))
                {
                    message = "Delete Face thành công nhưng không restore được mặt folded để Make Hole.";
                    return false;
                }

                LooseSize currentLooseSize = null;
                if (targetLooseSize != null)
                {
                    currentLooseSize = new LooseSize
                    {
                        WidthM = targetLooseSize.WidthM,
                        LengthM = targetLooseSize.LengthM
                    };
                }

                double[] foldedWizardPickPoint =
                    centers.FirstOrDefault(IsPoint)
                    ?? wizardPickPoint;

                holeWizardFeature =
                    TryCreateRepairHoleWizardCuts(
                        model,
                        currentFoldedFace,
                        foldedWizardPickPoint,
                        centers,
                        currentLooseSize == null ? null : directions,
                        pointFeatures,
                        currentLooseSize,
                        repairDiameterM,
                        depthM,
                        out createdCount,
                        out string wizardMessage);

                if (holeWizardFeature == null)
                {
                    message = "Đã tạo RH-P và Delete Face nhưng Make Hole/Hole Wizard thất bại: "
                        + wizardMessage;
                    return false;
                }

                ApplyRepairHoleFeatureName(
                    model,
                    holeWizardFeature,
                    options);

                TryGroupRepairHoleReferenceFeatures(
                    model,
                    fillFeatures,
                    pointFeatures,
                    repairDiameterM,
                    createdCount);

                Debug.WriteLine(
                    "[REPAIR HOLE FP] ordered rebuild success: RH-P -> DeleteFace -> HoleWizard -> FlatPattern. holes="
                    + createdCount.ToString(CultureInfo.InvariantCulture));

                success = true;
                return true;
            }
            finally
            {
                if (!success)
                {
                    // Roll back in reverse dependency order while FlatPattern is
                    // still suppressed.
                    if (holeWizardFeature != null)
                    {
                        TryDeleteRepairFeature(
                            model,
                            holeWizardFeature,
                            includeAbsorbed: true);
                    }

                    if (patchFeature != null)
                    {
                        TryDeleteRepairFeature(
                            model,
                            patchFeature,
                            includeAbsorbed: false);
                    }

                    CleanupFailedRepairHole(
                        model,
                        deleteFillBodiesFeature,
                        pointFeatures,
                        fillFeatures);
                }

                if (changedSuppression)
                {
                    Debug.WriteLine(
                        "[REPAIR HOLE FP] restoring FlatPattern ONLY AFTER Repair feature creation/cleanup.");

                    TrySetRepairFlatPatternSuppressed(
                        model,
                        flatPatternFeature,
                        suppress: false);
                }

                try
                {
                    model.EditRebuild3();
                    model.GraphicsRedraw2();
                }
                catch
                {
                }
            }
        }

        private bool TryRepairRebuildHoleGroupFlatPatternCurrentState(
            ModelDoc2 model,
            Face2 sourceFace,
            object facePersistReference,
            double[] wizardPickPoint,
            RepairHoleGroup selectedGroup,
            double repairDiameterM,
            double depthM,
            LooseSize targetLooseSize,
            MakeHoleOptions options,
            Feature flatPatternFeature,
            out int createdCount,
            out string message)
        {
            createdCount = 0;
            message = "";

            if (model == null
                || sourceFace == null
                || selectedGroup?.Candidates == null
                || selectedGroup.Candidates.Count == 0
                || flatPatternFeature == null)
            {
                message = "Dữ liệu FlatPattern Repair không hợp lệ.";
                return false;
            }

            // The whole command is defined in the currently displayed flat state.
            // Never switch to folded state here.
            if (TryGetFeatureSuppressedState(flatPatternFeature, out bool isSuppressed)
                && isSuppressed)
            {
                message = "FlatPattern đang suppressed. Hãy mở FlatPattern rồi chọn mặt phẳng cần Repair.";
                return false;
            }

            Debug.WriteLine(
                "[REPAIR HOLE FLAT] FlatPattern remains ACTIVE. feature="
                + SafeFeatureName(flatPatternFeature)
                + ", candidates="
                + selectedGroup.Candidates.Count.ToString(CultureInfo.InvariantCulture));

            Debug.WriteLine(
                "[REPAIR HOLE RH-P] associative FlatPattern path: "
                + "create Fill Surface references -> RH-P -> optional Delete Face + Patch -> Hole Wizard constrained to RH-P.");

            // Keep RH-P as the authoritative associative position reference.
            // Do not replace it with cached XYZ coordinates: cached coordinates are
            // only a scan-time aid and will not follow later model changes.
            bool ok = TryRepairRebuildHoleGroupDirectOrdered(
                model,
                sourceFace,
                facePersistReference,
                wizardPickPoint,
                selectedGroup,
                repairDiameterM,
                depthM,
                targetLooseSize,
                options,
                out createdCount,
                out message);

            // Safety invariant: this path must never suppress FlatPattern.
            if (TryGetFeatureSuppressedState(flatPatternFeature, out bool afterSuppressed)
                && afterSuppressed)
            {
                Debug.WriteLine(
                    "[REPAIR HOLE FLAT] SAFETY: FlatPattern unexpectedly became suppressed; restoring active state.");
                TrySetRepairFlatPatternSuppressed(
                    model,
                    flatPatternFeature,
                    suppress: false);
            }

            if (ok)
            {
                Debug.WriteLine(
                    "[REPAIR HOLE FLAT] success in FlatPattern CURRENT STATE. holes="
                    + createdCount.ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                Debug.WriteLine(
                    "[REPAIR HOLE FLAT] failed in FlatPattern CURRENT STATE. "
                    + (message ?? ""));
            }

            return ok;
        }

        private bool TryRepairRebuildHoleGroupFlatPatternFast(
            ModelDoc2 model,
            Face2 sourceFace,
            object facePersistReference,
            double[] wizardPickPoint,
            RepairHoleGroup selectedGroup,
            double repairDiameterM,
            double depthM,
            LooseSize targetLooseSize,
            MakeHoleOptions options,
            out int createdCount,
            out string message)
        {
            createdCount = 0;
            message = "";

            if (model == null
                || sourceFace == null
                || selectedGroup?.Candidates == null
                || selectedGroup.Candidates.Count == 0)
            {
                message = "Dữ liệu Fast FlatPattern Repair không hợp lệ.";
                return false;
            }

            List<double[]> centers = selectedGroup.Candidates
                .Select(candidate => candidate?.FallbackCenter)
                .Where(IsPoint)
                .Select(point => new double[3] { point[0], point[1], point[2] })
                .ToList();

            List<double[]> directions = selectedGroup.Candidates
                .Select(candidate => candidate?.MajorDirection)
                .Select(direction => IsPoint(direction)
                    ? new double[3] { direction[0], direction[1], direction[2] }
                    : null)
                .ToList();

            if (centers.Count != selectedGroup.Candidates.Count)
            {
                message = "Không có đủ tâm cached để dùng Fast FlatPattern Repair.";
                return false;
            }

            Debug.WriteLine(
                "[REPAIR HOLE FAST] direct centers. count="
                + centers.Count.ToString(CultureInfo.InvariantCulture)
                + ", no FillSurface, no RH-P, no RH-DelSurf.");

            // Resolve all side faces BEFORE Delete Face while the original loops
            // are still alive.  This is the only topology-dependent lookup needed.
            List<Face2> sideFaces =
                GetRepairHoleSideFaces(
                    sourceFace,
                    selectedGroup,
                    out Dictionary<Face2, int> faceToLoopIndex);

            if (sideFaces == null || sideFaces.Count == 0)
            {
                message = "Không tìm được mặt thành lỗ cho Fast Delete Face + Patch.";
                return false;
            }

            FacePlaneFrame frame = CreateFacePlaneFrame(sourceFace);

            if (!TryDeleteAndPatchRepairFacesCurrentState(
                    model,
                    sideFaces,
                    sourceFace,
                    faceToLoopIndex,
                    out Feature patchFeature,
                    out string patchError))
            {
                message = patchError;
                return false;
            }

            Face2 currentFace = TryRestoreRepairFace(model, facePersistReference);
            if (currentFace == null || !IsPlanarFace(currentFace))
            {
                currentFace = FindMatchingPlanarFace(model, frame);
            }

            if (currentFace == null || !IsPlanarFace(currentFace))
            {
                if (patchFeature != null)
                {
                    TryDeleteRepairFeature(model, patchFeature, includeAbsorbed: false);
                }
                message = "Delete Face thành công nhưng không restore được mặt FlatPattern.";
                return false;
            }

            Feature feature = TryCreateRepairHoleWizardCuts(
                model,
                currentFace,
                wizardPickPoint,
                centers,
                targetLooseSize == null ? null : directions,
                null,
                targetLooseSize,
                repairDiameterM,
                depthM,
                out createdCount,
                out string wizardMessage);

            if (feature == null)
            {
                if (patchFeature != null)
                {
                    TryDeleteRepairFeature(model, patchFeature, includeAbsorbed: false);
                }
                message = "Fast Delete Face thành công nhưng Hole Wizard thất bại: "
                    + wizardMessage;
                return false;
            }

            ApplyRepairHoleFeatureName(model, feature, options);

            Debug.WriteLine(
                "[REPAIR HOLE FAST] success. holes="
                + createdCount.ToString(CultureInfo.InvariantCulture));
            return true;
        }

        private bool TryRepairRebuildHoleGroupDirectOrdered(
            ModelDoc2 model,
            Face2 sourceFace,
            object facePersistReference,
            double[] wizardPickPoint,
            RepairHoleGroup selectedGroup,
            double repairDiameterM,
            double depthM,
            LooseSize targetLooseSize,
            MakeHoleOptions options,
            out int createdCount,
            out string message)
        {
            createdCount = 0;
            message = "";

            if (!TryBuildRepairReferencesForCandidates(
                    model,
                    sourceFace,
                    selectedGroup.Candidates,
                    out List<double[]> centers,
                    out List<double[]> directions,
                    out List<Feature> fillFeatures,
                    out string buildMessage))
            {
                message = buildMessage;
                return false;
            }

            List<Feature> pointFeatures =
                TryCreateRepairReferencePoints(
                    model,
                    fillFeatures);

            if (pointFeatures == null
                || pointFeatures.Count != selectedGroup.Candidates.Count
                || pointFeatures.Any(point => point == null))
            {
                CleanupFailedRepairHole(
                    model,
                    null,
                    pointFeatures,
                    fillFeatures);
                message = "Không tạo đủ RH-P trước Delete Face.";
                return false;
            }

            Feature deleteFillBodiesFeature =
                TryInsertDeleteBodyForRepairFillSurfaces(
                    model,
                    fillFeatures);

            if (deleteFillBodiesFeature == null)
            {
                CleanupFailedRepairHole(
                    model,
                    null,
                    pointFeatures,
                    fillFeatures);
                message = "Không tạo được RH-DelSurf trước Delete Face.";
                return false;
            }

            List<Face2> sideFaces =
                GetRepairHoleSideFaces(
                    sourceFace,
                    selectedGroup,
                    out Dictionary<Face2, int> faceToLoopIndex);

            if (sideFaces == null || sideFaces.Count == 0)
            {
                CleanupFailedRepairHole(
                    model,
                    deleteFillBodiesFeature,
                    pointFeatures,
                    fillFeatures);
                message = "Không tìm được mặt thành lỗ để Delete Face + Patch.";
                return false;
            }

            if (!TryDeleteAndPatchRepairFacesCurrentState(
                    model,
                    sideFaces,
                    sourceFace,
                    faceToLoopIndex,
                    out Feature patchFeature,
                    out string patchError))
            {
                CleanupFailedRepairHole(
                    model,
                    deleteFillBodiesFeature,
                    pointFeatures,
                    fillFeatures);
                message = patchError;
                return false;
            }

            FacePlaneFrame frame = CreateFacePlaneFrame(sourceFace);
            Face2 currentFace =
                TryRestoreRepairFace(
                    model,
                    facePersistReference);

            if (currentFace == null || !IsPlanarFace(currentFace))
            {
                currentFace =
                    FindMatchingPlanarFace(
                        model,
                        frame);
            }

            if (currentFace == null || !IsPlanarFace(currentFace))
            {
                TryDeleteRepairFeature(
                    model,
                    patchFeature,
                    includeAbsorbed: false);
                CleanupFailedRepairHole(
                    model,
                    deleteFillBodiesFeature,
                    pointFeatures,
                    fillFeatures);
                message = "Delete Face thành công nhưng không restore được mặt để Hole Wizard.";
                return false;
            }

            centers = pointFeatures
                .Select(TryGetReferencePointCoordinates)
                .ToList();

            if (centers.Any(point => !IsPoint(point)))
            {
                TryDeleteRepairFeature(
                    model,
                    patchFeature,
                    includeAbsorbed: false);
                CleanupFailedRepairHole(
                    model,
                    deleteFillBodiesFeature,
                    pointFeatures,
                    fillFeatures);
                message = "Không đọc lại được tọa độ RH-P sau Delete Face.";
                return false;
            }

            LooseSize currentLooseSize = null;
            if (targetLooseSize != null)
            {
                currentLooseSize = new LooseSize
                {
                    WidthM = targetLooseSize.WidthM,
                    LengthM = targetLooseSize.LengthM
                };
            }

            Feature feature =
                TryCreateRepairHoleWizardCuts(
                    model,
                    currentFace,
                    wizardPickPoint,
                    centers,
                    currentLooseSize == null ? null : directions,
                    pointFeatures,
                    currentLooseSize,
                    repairDiameterM,
                    depthM,
                    out createdCount,
                    out string wizardMessage);

            if (feature == null)
            {
                TryDeleteRepairFeature(
                    model,
                    patchFeature,
                    includeAbsorbed: false);
                CleanupFailedRepairHole(
                    model,
                    deleteFillBodiesFeature,
                    pointFeatures,
                    fillFeatures);
                message = "Delete Face thành công nhưng Hole Wizard thất bại: "
                    + wizardMessage;
                return false;
            }

            ApplyRepairHoleFeatureName(
                model,
                feature,
                options);

            TryGroupRepairHoleReferenceFeatures(
                model,
                fillFeatures,
                pointFeatures,
                repairDiameterM,
                createdCount);

            return true;
        }

        private bool TryRepairRebuildHoleGroup(
            ModelDoc2 model,
            Face2 sourceFace,
            object facePersistReference,
            double[] wizardPickPoint,
            RepairHoleGroup selectedGroup,
            double repairDiameterM,
            double depthM,
            LooseSize targetLooseSize,
            MakeHoleOptions options,
            out int createdCount,
            out string message)
        {
            createdCount = 0;
            message = "";

            if (model == null
                || sourceFace == null
                || selectedGroup?.Candidates == null
                || selectedGroup.Candidates.Count == 0
                || repairDiameterM <= 1E-06)
            {
                message = "Thông số Rebuild Repair không hợp lệ.";
                return false;
            }

            Feature flatPatternFeature =
                GetRepairFlatPatternFeature(
                    model,
                    sourceFace);

            bool sourceIsFlatPattern = false;
            try
            {
                Feature sourceFeature =
                    sourceFace.GetFeature() as Feature;
                sourceIsFlatPattern =
                    sourceFeature != null
                    && string.Equals(
                        sourceFeature.GetTypeName2(),
                        "FlatPattern",
                        StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
            }

            if (sourceIsFlatPattern && flatPatternFeature != null)
            {
                // Repair Hole is intentionally a FLAT-PATTERN operation.
                // The selected FlatPattern face is the authoritative geometry.
                // Do NOT suppress FlatPattern and do NOT map the candidates back
                // to folded CurvePattern/HoleWzd instances.  Creating the repair
                // in folded state makes a true folded cylinder unfold into a
                // deformed profile again, which defeats the purpose of Repair Hole.
                Debug.WriteLine(
                    "[REPAIR HOLE FLAT] mode=FlatPattern CURRENT STATE: "
                    + "keep FlatPattern active -> create RH-P on flat loops -> Delete Face + Patch on flat walls -> Hole Wizard on flat face. NO FOLDED MAPPING.");

                return TryRepairRebuildHoleGroupFlatPatternCurrentState(
                    model,
                    sourceFace,
                    facePersistReference,
                    wizardPickPoint,
                    selectedGroup,
                    repairDiameterM,
                    depthM,
                    targetLooseSize,
                    options,
                    flatPatternFeature,
                    out createdCount,
                    out message);
            }

            Debug.WriteLine(
                "[REPAIR HOLE BATCH] ordered mode=Direct: "
                + "create RH-P -> Delete Face -> Hole Wizard.");

            return TryRepairRebuildHoleGroupDirectOrdered(
                model,
                sourceFace,
                facePersistReference,
                wizardPickPoint,
                selectedGroup,
                repairDiameterM,
                depthM,
                targetLooseSize,
                options,
                out createdCount,
                out message);
        }

        private bool TryRepairSingleHoleGroup(
            ModelDoc2 model,
            Face2 sourceFace,
            object facePersistReference,
            double[] wizardPickPoint,
            RepairHoleGroup selectedGroup,
            double repairDiameterM,
            double depthM,
            LooseSize targetLooseSize,
            MakeHoleOptions options,
            out int createdCount,
            out string message)
        {
            createdCount = 0;
            message = "";

            if (model == null
                || sourceFace == null
                || selectedGroup == null
                || selectedGroup.Candidates == null
                || selectedGroup.Candidates.Count == 0
                || repairDiameterM <= 1E-06)
            {
                message = "Dữ liệu nhóm Repair không hợp lệ.";
                return false;
            }

            // RH-P is intentionally retained even when the target fully contains
            // the old opening.  The Repair Hole feature must remain associative
            // when the sheet-metal geometry changes later; therefore a direct
            // cached-XYZ Hole Wizard fast path is not allowed here.

            if (!TryBuildRepairReferencesForCandidates(
                    model,
                    sourceFace,
                    selectedGroup.Candidates,
                    out List<double[]> centers,
                    out List<double[]> directions,
                    out List<Feature> fillFeatures,
                    out string buildMessage))
            {
                message = buildMessage;
                return false;
            }

            List<Feature> pointFeatures = TryCreateRepairReferencePoints(model, fillFeatures);
            bool pointsOk = pointFeatures != null
                && pointFeatures.Count == fillFeatures.Count
                && pointFeatures.All(p => p != null);

            if (!pointsOk)
            {
                CleanupFailedRepairHole(model, null, pointFeatures, fillFeatures);
                message = "Có tâm lỗ không tạo được Reference Point RH-P.";
                return false;
            }

            Feature deleteFillBodiesFeature =
                TryInsertDeleteBodyForRepairFillSurfaces(model, fillFeatures);

            if (deleteFillBodiesFeature == null)
            {
                CleanupFailedRepairHole(model, null, pointFeatures, fillFeatures);
                message = "Không xóa/ẩn được temporary Fill Surface body.";
                return false;
            }

            try
            {
                model.EditRebuild3();
            }
            catch
            {
            }

            Face2 currentFace = TryRestoreRepairFace(model, facePersistReference);
            if (currentFace == null || !IsPlanarFace(currentFace))
            {
                CleanupFailedRepairHole(
                    model,
                    deleteFillBodiesFeature,
                    pointFeatures,
                    fillFeatures);
                message = "Không restore được mặt gốc trước khi tạo Hole Wizard.";
                return false;
            }

            LooseSize currentLooseSize = null;
            if (targetLooseSize != null)
            {
                currentLooseSize = new LooseSize
                {
                    WidthM = targetLooseSize.WidthM,
                    LengthM = targetLooseSize.LengthM
                };
            }
            Feature feature;
            string wizardMessage;

            if (currentLooseSize == null)
            {
                feature = TryCreateRepairHoleWizardCuts(
                    model,
                    currentFace,
                    wizardPickPoint,
                    centers,
                    null,
                    pointFeatures,
                    null,
                    repairDiameterM,
                    depthM,
                    out createdCount,
                    out wizardMessage);
            }
            else
            {
                feature = TryCreateRepairHoleWizardCuts(
                    model,
                    currentFace,
                    wizardPickPoint,
                    centers,
                    directions,
                    pointFeatures,
                    currentLooseSize,
                    repairDiameterM,
                    depthM,
                    out createdCount,
                    out wizardMessage);
            }

            if (feature == null)
            {
                CleanupFailedRepairHole(
                    model,
                    deleteFillBodiesFeature,
                    pointFeatures,
                    fillFeatures);
                message = "Không tạo được Hole Wizard: " + wizardMessage;
                return false;
            }

            ApplyRepairHoleFeatureName(model, feature, options);
            TryGroupRepairHoleReferenceFeatures(
                model,
                fillFeatures,
                pointFeatures,
                repairDiameterM,
                createdCount);

            return true;
        }

        private bool TryRepairHolesFromPlanarFace(
            ModelDoc2 model,
            Face2 face,
            double[] wizardPickPoint,
            double diameterM,
            double depthM,
            LooseSize looseSize,
            MakeHoleOptions options,
            out int repairedCount,
            out string message)
        {
            repairedCount = 0;
            message = "";

            if (model == null || face == null || depthM <= 1E-06)
            {
                message = "Thông số Repair Hole không hợp lệ.";
                return false;
            }

            List<RepairHoleLoopCandidate> initialCandidates =
                ScanRepairHoleLoops(face, out string scanMessage);

            if (initialCandidates == null || initialCandidates.Count == 0)
            {
                message = !string.IsNullOrWhiteSpace(scanMessage)
                    ? scanMessage
                    : "Không tìm thấy lỗ méo cần Repair. Lỗ tròn hoàn chỉnh không được Repair.";
                return false;
            }

            List<RepairHoleGroup> initialGroups =
                GroupRepairHoleCandidates(initialCandidates);
            if (initialGroups == null || initialGroups.Count == 0)
            {
                message = "Không phân nhóm được lỗ méo nào trên mặt đã chọn.";
                return false;
            }

            List<RepairHoleBatchItem> repairItems = null;
            List<RepairHoleBatchItem> previousInput = null;

            // Keep the table open/re-openable when the user rejects Rebuild Repair.
            // Previous values are preserved so No means "quay lại bảng", not cancel.
            while (true)
            {
                using (RepairHoleSourceSelectionDialog dialog =
                    new RepairHoleSourceSelectionDialog(initialGroups, looseSize, previousInput))
                {
                    DialogResult result = dialog.ShowDialog();
                    if (result != DialogResult.OK)
                    {
                        message = "Người dùng đã hủy Repair Hole.";
                        return false;
                    }

                    repairItems = dialog.SelectedRepairs;
                }

                if (repairItems == null || repairItems.Count == 0)
                {
                    message = "Không có nhóm lỗ nào được nhập kích thước Repair.";
                    return false;
                }

                List<RepairHoleBatchItem> rebuildItems =
                    MarkRepairItemsRequiringRebuild(face, initialGroups, repairItems);

                if (rebuildItems.Count == 0)
                {
                    break;
                }

                DialogResult rebuildResult = MessageBox.Show(
                    BuildRebuildRepairWarning(rebuildItems),
                    "Repair Hole",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);

                if (rebuildResult == DialogResult.Yes)
                {
                    break;
                }

                // No = return to the same table and keep all entered values.
                previousInput = repairItems;
            }

            return ExecuteRepairHoleBatchCore(
                model,
                face,
                wizardPickPoint,
                depthM,
                options,
                repairItems,
                out repairedCount,
                out message);
        }

        private bool TryExecuteRepairHoleBatchFlatPatternFast(
            ModelDoc2 model,
            Face2 sourceFace,
            object facePersistReference,
            double[] wizardPickPoint,
            double depthM,
            MakeHoleOptions options,
            List<RepairHoleBatchItem> repairItems,
            out bool applicable,
            out int repairedCount,
            out string message)
        {
            applicable = false;
            repairedCount = 0;
            message = "";

            if (model == null
                || sourceFace == null
                || repairItems == null
                || repairItems.Count == 0
                || repairLastScannedGroups == null
                || repairLastScannedGroups.Count == 0
                || repairLastScannedFace == null
                || !AreSameEntities(repairLastScannedFace, sourceFace))
            {
                return false;
            }

            Feature sourceFeature = null;
            try
            {
                sourceFeature = sourceFace.GetFeature() as Feature;
            }
            catch
            {
            }

            if (sourceFeature == null
                || !string.Equals(
                    sourceFeature.GetTypeName2(),
                    "FlatPattern",
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            List<RepairHoleGroup> mappedGroups = new List<RepairHoleGroup>();
            foreach (RepairHoleBatchItem item in repairItems)
            {
                RepairHoleGroup group =
                    FindMatchingRepairHoleGroup(repairLastScannedGroups, item);
                if (group == null
                    || group.Count != item.SourceCount
                    || group.Candidates == null
                    || group.Candidates.Count == 0)
                {
                    return false;
                }
                mappedGroups.Add(group);
            }

            applicable = true;
            Debug.WriteLine(
                "[REPAIR HOLE FAST BATCH] START groups="
                + repairItems.Count.ToString(CultureInfo.InvariantCulture)
                + ", reuse one TaskPane scan, KEEP associative RH-P, one optional DeleteFace batch.");

            // Build all associative references before any topology-changing operation.
            // This is the part we must NOT optimize away: RH-P follows the original
            // hole geometry when the sheet-metal part changes later.
            PreserveRepairBoundaryEdges(mappedGroups.SelectMany(group => group.Candidates));
            List<List<Feature>> groupFillFeatures = new List<List<Feature>>();
            List<List<Feature>> groupPointFeatures = new List<List<Feature>>();
            List<List<double[]>> groupDirections = new List<List<double[]>>();
            List<Feature> allFillFeatures = new List<Feature>();
            List<Feature> allPointFeatures = new List<Feature>();

            for (int i = 0; i < mappedGroups.Count; i++)
            {
                RepairHoleGroup group = mappedGroups[i];
                if (!TryBuildRepairReferencesForCandidates(
                        model,
                        sourceFace,
                        group.Candidates,
                        out List<double[]> initialCenters,
                        out List<double[]> directions,
                        out List<Feature> fillFeatures,
                        out string buildMessage))
                {
                    CleanupFailedRepairHole(
                        model,
                        null,
                        allPointFeatures,
                        allFillFeatures);
                    message = "Không tạo được associative reference cho "
                        + repairItems[i].SourceDisplayText
                        + ": " + buildMessage;
                    return false;
                }

                List<Feature> pointFeatures =
                    TryCreateRepairReferencePoints(model, fillFeatures);

                bool pointsOk = pointFeatures != null
                    && pointFeatures.Count == group.Candidates.Count
                    && pointFeatures.All(point => point != null);

                if (!pointsOk)
                {
                    if (pointFeatures != null)
                    {
                        allPointFeatures.AddRange(pointFeatures.Where(point => point != null));
                    }
                    if (fillFeatures != null)
                    {
                        allFillFeatures.AddRange(fillFeatures.Where(fill => fill != null));
                    }
                    CleanupFailedRepairHole(
                        model,
                        null,
                        allPointFeatures,
                        allFillFeatures);
                    message = "Không tạo đủ RH-P cho "
                        + repairItems[i].SourceDisplayText
                        + ".";
                    return false;
                }

                groupFillFeatures.Add(fillFeatures);
                groupPointFeatures.Add(pointFeatures);
                groupDirections.Add(directions);
                allFillFeatures.AddRange(fillFeatures.Where(fill => fill != null));
                allPointFeatures.AddRange(pointFeatures.Where(point => point != null));

                Debug.WriteLine(
                    "[REPAIR HOLE RH-P] group "
                    + (i + 1).ToString(CultureInfo.InvariantCulture)
                    + "/"
                    + mappedGroups.Count.ToString(CultureInfo.InvariantCulture)
                    + ", RH-P="
                    + pointFeatures.Count.ToString(CultureInfo.InvariantCulture)
                    + "/"
                    + group.Candidates.Count.ToString(CultureInfo.InvariantCulture));
            }

            Feature deleteFillBodiesFeature =
                TryInsertDeleteBodyForRepairFillSurfaces(
                    model,
                    allFillFeatures);

            if (deleteFillBodiesFeature == null)
            {
                CleanupFailedRepairHole(
                    model,
                    null,
                    allPointFeatures,
                    allFillFeatures);
                message = "Không tạo được RH-DelSurf cho associative RH-P batch.";
                return false;
            }

            // Collect all holes that actually need topology repair, but keep a
            // single Delete Face + Patch call for performance.
            List<Face2> allPatchFaces = new List<Face2>();
            Dictionary<Face2, int> allFaceToLoopIndex = new Dictionary<Face2, int>();

            for (int i = 0; i < repairItems.Count; i++)
            {
                if (!repairItems[i].RequiresRebuildRepair)
                {
                    continue;
                }

                List<Face2> groupFaces = GetRepairHoleSideFaces(
                    sourceFace,
                    mappedGroups[i],
                    out Dictionary<Face2, int> groupFaceToLoopIndex);

                if (groupFaces == null || groupFaces.Count == 0)
                {
                    CleanupFailedRepairHole(
                        model,
                        deleteFillBodiesFeature,
                        allPointFeatures,
                        allFillFeatures);
                    message = "Không tìm được mặt thành lỗ cho "
                        + repairItems[i].SourceDisplayText
                        + ".";
                    return false;
                }

                foreach (Face2 face in groupFaces)
                {
                    if (face == null)
                    {
                        continue;
                    }

                    bool exists = allPatchFaces.Any(existing => AreSameEntities(existing, face));
                    if (!exists)
                    {
                        allPatchFaces.Add(face);
                        int loopIndex = -1;
                        if (groupFaceToLoopIndex != null)
                        {
                            foreach (KeyValuePair<Face2, int> pair in groupFaceToLoopIndex)
                            {
                                if (AreSameEntities(pair.Key, face))
                                {
                                    loopIndex = pair.Value;
                                    break;
                                }
                            }
                        }
                        allFaceToLoopIndex[face] = loopIndex;
                    }
                }
            }

            FacePlaneFrame frame = CreateFacePlaneFrame(sourceFace);
            Feature patchFeature = null;

            if (allPatchFaces.Count > 0)
            {
                Debug.WriteLine(
                    "[REPAIR HOLE FAST BATCH] patch faces="
                    + allPatchFaces.Count.ToString(CultureInfo.InvariantCulture)
                    + " -> ONE Delete Face + Patch AFTER RH-P creation.");

                if (!TryDeleteAndPatchRepairFacesCurrentState(
                        model,
                        allPatchFaces,
                        sourceFace,
                        allFaceToLoopIndex,
                        out patchFeature,
                        out string patchError))
                {
                    CleanupFailedRepairHole(
                        model,
                        deleteFillBodiesFeature,
                        allPointFeatures,
                        allFillFeatures);
                    message = patchError;
                    return false;
                }
            }

            Face2 currentFace = TryRestoreRepairFace(model, facePersistReference);
            if (currentFace == null || !IsPlanarFace(currentFace))
            {
                currentFace = FindMatchingPlanarFace(model, frame);
            }

            if (currentFace == null || !IsPlanarFace(currentFace))
            {
                if (patchFeature != null)
                {
                    TryDeleteRepairFeature(model, patchFeature, includeAbsorbed: false);
                }
                CleanupFailedRepairHole(
                    model,
                    deleteFillBodiesFeature,
                    allPointFeatures,
                    allFillFeatures);
                message = "Không restore được mặt FlatPattern sau batch Patch.";
                return false;
            }

            List<Feature> createdFeatures = new List<Feature>();
            int totalCreated = 0;

            for (int i = 0; i < repairItems.Count; i++)
            {
                RepairHoleBatchItem item = repairItems[i];
                List<Feature> pointFeatures = groupPointFeatures[i];

                // Read positions from RH-P after the topology repair.  This keeps
                // Hole Wizard positioning driven by the associative reference
                // features, not by stale scan-time XYZ coordinates.
                List<double[]> centers = pointFeatures
                    .Select(TryGetReferencePointCoordinates)
                    .ToList();

                if (centers.Count != pointFeatures.Count
                    || centers.Any(point => !IsPoint(point)))
                {
                    for (int j = createdFeatures.Count - 1; j >= 0; j--)
                    {
                        TryDeleteRepairFeature(model, createdFeatures[j], includeAbsorbed: true);
                    }
                    if (patchFeature != null)
                    {
                        TryDeleteRepairFeature(model, patchFeature, includeAbsorbed: false);
                    }
                    CleanupFailedRepairHole(
                        model,
                        deleteFillBodiesFeature,
                        allPointFeatures,
                        allFillFeatures);
                    message = "Không đọc lại được tọa độ RH-P cho "
                        + item.SourceDisplayText
                        + ".";
                    return false;
                }

                LooseSize looseSize = item.RepairAsLoose
                    ? new LooseSize
                    {
                        WidthM = item.RepairSlotWidthMm / 1000.0,
                        LengthM = item.RepairSlotLengthMm / 1000.0
                    }
                    : null;

                double diameterM = item.RepairDiameterMm / 1000.0;
                Feature feature = TryCreateRepairHoleWizardCuts(
                    model,
                    currentFace,
                    wizardPickPoint,
                    centers,
                    looseSize == null ? null : groupDirections[i],
                    pointFeatures,
                    looseSize,
                    diameterM,
                    depthM,
                    out int createdCount,
                    out string wizardMessage);

                if (feature == null)
                {
                    for (int j = createdFeatures.Count - 1; j >= 0; j--)
                    {
                        TryDeleteRepairFeature(model, createdFeatures[j], includeAbsorbed: true);
                    }
                    if (patchFeature != null)
                    {
                        TryDeleteRepairFeature(model, patchFeature, includeAbsorbed: false);
                    }
                    CleanupFailedRepairHole(
                        model,
                        deleteFillBodiesFeature,
                        allPointFeatures,
                        allFillFeatures);
                    message = "Associative batch lỗi tại "
                        + item.SourceDisplayText
                        + " -> "
                        + GetRepairTargetDescription(item)
                        + ": "
                        + wizardMessage;
                    return false;
                }

                createdFeatures.Add(feature);
                ApplyRepairHoleFeatureName(model, feature, options);
                totalCreated += createdCount;

                TryGroupRepairHoleReferenceFeatures(
                    model,
                    groupFillFeatures[i],
                    pointFeatures,
                    diameterM,
                    createdCount);

                Debug.WriteLine(
                    "[REPAIR HOLE FAST BATCH] HW "
                    + (i + 1).ToString(CultureInfo.InvariantCulture)
                    + "/"
                    + repairItems.Count.ToString(CultureInfo.InvariantCulture)
                    + ", holes="
                    + createdCount.ToString(CultureInfo.InvariantCulture)
                    + ", drivenByRH-P=True");

                if (i + 1 < repairItems.Count)
                {
                    Face2 restored = TryRestoreRepairFace(model, facePersistReference);
                    if (restored != null && IsPlanarFace(restored))
                    {
                        currentFace = restored;
                    }
                    else
                    {
                        currentFace = FindMatchingPlanarFace(model, frame);
                    }

                    if (currentFace == null || !IsPlanarFace(currentFace))
                    {
                        message = "Không restore được mặt cho nhóm Repair kế tiếp.";
                        return false;
                    }
                }
            }

            try
            {
                model.EditRebuild3();
                model.GraphicsRedraw2();
            }
            catch
            {
            }

            repairedCount = totalCreated;
            message = "Đã Repair "
                + repairItems.Count.ToString(CultureInfo.InvariantCulture)
                + " nhóm / "
                + totalCreated.ToString(CultureInfo.InvariantCulture)
                + " lỗ. RH-P được giữ lại để vị trí Hole Wizard cập nhật theo model.";

            repairLastScannedFace = null;
            repairLastScannedGroups = null;

            Debug.WriteLine(
                "[REPAIR HOLE FAST BATCH] SUCCESS totalHoles="
                + totalCreated.ToString(CultureInfo.InvariantCulture)
                + ", associativeRH-P=True");
            return true;
        }

        private bool ExecuteRepairHoleBatchCore(
            ModelDoc2 model,
            Face2 sourceFace,
            double[] wizardPickPoint,
            double depthM,
            MakeHoleOptions options,
            List<RepairHoleBatchItem> repairItems,
            out int repairedCount,
            out string message)
        {
            repairedCount = 0;
            message = "";

            if (model == null
                || sourceFace == null
                || repairItems == null
                || repairItems.Count == 0
                || depthM <= 1E-06)
            {
                message = "Thông số Repair Hole không hợp lệ.";
                return false;
            }

            object facePersistReference =
                TryGetRepairPersistentReference(
                    model,
                    sourceFace);

            if (facePersistReference == null)
            {
                message = "Không tạo được persistent reference của mặt gốc.";
                return false;
            }

            if (TryExecuteRepairHoleBatchFlatPatternFast(
                    model,
                    sourceFace,
                    facePersistReference,
                    wizardPickPoint,
                    depthM,
                    options,
                    repairItems,
                    out bool fastApplicable,
                    out repairedCount,
                    out message))
            {
                return true;
            }

            if (fastApplicable)
            {
                // Fast mode was applicable but failed after it started. Do not
                // silently re-enter the legacy path against partially changed
                // topology. The error message already explains the failing step.
                return false;
            }

            int totalCreated = 0;
            int completedGroups = 0;

            for (int i = 0; i < repairItems.Count; i++)
            {
                RepairHoleBatchItem item = repairItems[i];

                // Hole Wizard rebuild changes topology. Never reuse the Edge COM objects
                // captured by the first scan. Restore the source face and scan again for
                // every group so 3.3, 4.2, ... become separate safe features.
                Face2 currentFace = TryRestoreRepairFace(model, facePersistReference);
                if (currentFace == null || !IsPlanarFace(currentFace))
                {
                    message = "Đã Repair " + completedGroups
                        + " nhóm, sau đó không restore được mặt gốc cho "
                        + item.SourceDisplayText + ".";
                    return false;
                }

                string freshScanMessage = "";
                List<RepairHoleGroup> freshGroups = null;

                // V19: before the first topology edit, the TaskPane scan is still
                // fresh and its Edge COM objects are valid. Reuse it once. After a
                // group creates/deletes features we intentionally rescan for the
                // next group because topology may have changed.
                if (i == 0
                    && repairLastScannedGroups != null
                    && repairLastScannedFace != null
                    && AreSameEntities(repairLastScannedFace, currentFace))
                {
                    freshGroups = repairLastScannedGroups;
                    Debug.WriteLine("[REPAIR HOLE FAST] reuse TaskPane scan for first batch group.");
                }
                else
                {
                    List<RepairHoleLoopCandidate> freshCandidates =
                        ScanRepairHoleLoops(currentFace, out freshScanMessage);
                    freshGroups = GroupRepairHoleCandidates(freshCandidates);
                }

                RepairHoleGroup freshGroup =
                    FindMatchingRepairHoleGroup(freshGroups, item);

                if (freshGroup == null)
                {
                    Debug.WriteLine("[REPAIR HOLE BATCH] group not found after rebuild. source="
                        + item.SourceDisplayText + ", scan=" + freshScanMessage);
                    message = "Không tìm lại được nhóm " + item.SourceDisplayText
                        + " sau rebuild. Repair đã dừng để tránh chọn sai lỗ.";
                    return false;
                }

                if (freshGroup.Count != item.SourceCount)
                {
                    message = "Số lượng lỗ của " + item.SourceDisplayText
                        + " đã thay đổi sau rebuild (ban đầu "
                        + item.SourceCount.ToString(CultureInfo.InvariantCulture)
                        + ", hiện tại "
                        + freshGroup.Count.ToString(CultureInfo.InvariantCulture)
                        + "). Repair đã dừng để tránh tạo sai.";
                    return false;
                }

                double repairDiameterM = item.RepairDiameterMm / 1000.0;
                LooseSize targetLooseSize = null;
                if (item.RepairAsLoose)
                {
                    targetLooseSize = new LooseSize
                    {
                        WidthM = item.RepairSlotWidthMm / 1000.0,
                        LengthM = item.RepairSlotLengthMm / 1000.0
                    };
                }

                string targetDescription = GetRepairTargetDescription(item);

                Debug.WriteLine("[REPAIR HOLE BATCH] START "
                    + item.SourceDisplayText
                    + " -> " + targetDescription
                    + ", count=" + freshGroup.Count.ToString(CultureInfo.InvariantCulture));

                bool groupOk;
                int createdCount;
                string groupMessage;

                if (item.RequiresRebuildRepair)
                {
                    Debug.WriteLine("[REPAIR HOLE BATCH] mode=DELETE FACE + PATCH before Hole Wizard");
                    groupOk = TryRepairRebuildHoleGroup(
                        model,
                        currentFace,
                        facePersistReference,
                        wizardPickPoint,
                        freshGroup,
                        repairDiameterM,
                        depthM,
                        targetLooseSize,
                        options,
                        out createdCount,
                        out groupMessage);
                }
                else
                {
                    groupOk = TryRepairSingleHoleGroup(
                        model,
                        currentFace,
                        facePersistReference,
                        wizardPickPoint,
                        freshGroup,
                        repairDiameterM,
                        depthM,
                        targetLooseSize,
                        options,
                        out createdCount,
                        out groupMessage);
                }

                if (!groupOk)
                {
                    message = "Đã Repair " + completedGroups
                        + " nhóm. Lỗi tại " + item.SourceDisplayText
                        + " -> " + targetDescription
                        + ": " + groupMessage;
                    return false;
                }

                completedGroups++;
                totalCreated += createdCount;

                try
                {
                    model.EditRebuild3();
                    model.GraphicsRedraw2();
                }
                catch
                {
                }
            }

            repairedCount = totalCreated;
            message = "Đã Repair "
                + completedGroups.ToString(CultureInfo.InvariantCulture)
                + " nhóm / "
                + totalCreated.ToString(CultureInfo.InvariantCulture)
                + " lỗ. Mỗi nhóm được tạo thành một Hole Wizard feature riêng.";
            return true;
        }

        private void ApplyRepairHoleFeatureName(
            ModelDoc2 model,
            Feature feature,
            MakeHoleOptions options)
        {
            if (model == null || feature == null || options == null)
            {
                return;
            }
            if (!string.IsNullOrWhiteSpace(options.HoleLabel))
            {
                try
                {
                    var geometry = ADDIN.HoleManagement.HoleGeometryAnalyzer.Analyze(feature,
                        ADDIN.HoleManagement.HoleFeatureClassifier.Classify(feature));
                    ADDIN.HoleManagement.HoleMetadataService.Initialize(swApp);
                    ADDIN.HoleManagement.HoleMetadataService.Write(model, feature,
                        new ADDIN.HoleManagement.HoleMetadata
                        {
                            FamilyId = Guid.NewGuid().ToString("N"),
                            Label = options.HoleLabel.Trim(),
                            DiameterMm = geometry == null ? (double?)options.DiameterMm : geometry.DiameterMm,
                            Role = "Repair"
                        });
                }
                catch (Exception ex) { Debug.WriteLine("[REPAIR HOLE] Metadata failed: " + ex.Message); }
            }
            string requestedName = BuildPaintFeatureName(options);
            if (string.IsNullOrWhiteSpace(requestedName))
            {
                return;
            }
            try
            {
                string oldName = SafeFeatureName(feature);
                string newName = MakeUniqueFeatureName(model, requestedName);
                feature.Name = newName;
                Debug.WriteLine("[REPAIR HOLE] name/paint applied. old=" + oldName
                    + ", new=" + newName
                    + ", paint=" + options.Paint);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE] name/paint failed: " + ex.Message);
            }
        }

        private object TryGetRepairPersistentReference(ModelDoc2 model, Face2 face)
        {
            if (model == null || face == null)
            {
                return null;
            }
            try
            {
                object persistReference = model.Extension.GetPersistReference3(face);
                Debug.WriteLine("[REPAIR HOLE] source face persistent reference="
                    + ((persistReference == null) ? "null" : "ok"));
                return persistReference;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE] get source face persistent reference failed: "
                    + ex.GetType().Name + " - " + ex.Message);
                return null;
            }
        }

        private Face2 TryRestoreRepairFace(ModelDoc2 model, object persistReference)
        {
            if (model == null || persistReference == null)
            {
                return null;
            }
            try
            {
                int errorCode;
                object restored = model.Extension.GetObjectByPersistReference3(
                    persistReference,
                    out errorCode);
                Face2 face = restored as Face2;
                Debug.WriteLine("[REPAIR HOLE] restore source face. errorCode=" + errorCode
                    + ", face=" + ((face == null) ? "null" : "ok"));
                return face;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE] restore source face failed: "
                    + ex.GetType().Name + " - " + ex.Message);
                return null;
            }
        }

        private bool TrySetCurvePatternSpacingControls(List<AutomationElement> controls, double spacingMm)
        {
            if (controls == null || spacingMm <= 0.0)
            {
                return false;
            }
            string value = spacingMm.ToString("0.###", CultureInfo.InvariantCulture) + "mm";
            List<AutomationElement> candidates = controls.Where((AutomationElement control) => TryParseAutomationLengthMm(GetAutomationValue(control), out _)).Take(4).ToList();
            if (candidates.Any((AutomationElement control) => TryParseAutomationLengthMm(GetAutomationValue(control), out var currentMm) && Math.Abs(currentMm - spacingMm) <= 0.01))
            {
                return true;
            }
            foreach (AutomationElement candidate in candidates)
            {
                if (TrySetAutomationValue(candidate, value))
                {
                    Application.DoEvents();
                    Debug.WriteLine("[MAKE HOLE] UIA spacing control set to " + value + ".");
                    return true;
                }
            }
            return false;
        }

        private bool TryParseAutomationLengthMm(string value, out double lengthMm)
        {
            lengthMm = 0.0;
            if (string.IsNullOrWhiteSpace(value) || value.IndexOf("mm", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return false;
            }
            string number = value.Replace("mm", "").Replace("MM", "").Trim().Replace(',', '.');
            return double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out lengthMm);
        }

        private bool TryAcceptCurvePatternPropertyManager()
        {
            try
            {
                Application.DoEvents();
                Thread.Sleep(500);
                Application.DoEvents();
                bool accepted = swApp != null && swApp.RunCommand(-2, "Accept Curve Driven Pattern");
                Debug.WriteLine("[MAKE HOLE] Curve Pattern PropertyManager accept command=" + accepted);
                Application.DoEvents();
                Thread.Sleep(700);
                Application.DoEvents();
                if (IsCurvePatternPropertyManagerVisible())
                {
                    Debug.WriteLine("[MAKE HOLE] Curve Pattern PropertyManager is still visible; retry accept.");
                    bool retryAccepted = swApp != null && swApp.RunCommand(-2, "Accept Curve Driven Pattern retry");
                    accepted = accepted || retryAccepted;
                    Application.DoEvents();
                    Thread.Sleep(500);
                    Application.DoEvents();
                    Debug.WriteLine("[MAKE HOLE] Curve Pattern PropertyManager retry accept=" + retryAccepted + ", stillVisible=" + IsCurvePatternPropertyManagerVisible());
                }
                return accepted;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Curve Pattern PropertyManager accept failed: " + ex.Message);
                return false;
            }
        }

        private bool TryCreateRepairFillSurfaceCenter(ModelDoc2 model, RepairHoleLoopCandidate candidate, FacePlaneFrame planeFrame, out Feature fillFeature, out double[] center)
        {
            fillFeature = null;
            center = null;
            if (model == null || candidate == null || candidate.Edges == null || candidate.Edges.Count == 0)
            {
                return false;
            }
            if (!TryCreateRepairFillSurface(model, candidate, out fillFeature))
            {
                return false;
            }
            fillFeature.Name = "RH-F" + candidate.Index;
            if (TryGetRepairFillSurfaceCenter(fillFeature, planeFrame, out var center2) && IsPoint(center2))
            {
                center = ((planeFrame != null) ? planeFrame.ProjectToPlane(center2) : center2);
                Debug.WriteLine("[REPAIR HOLE] loop " + candidate.Index + " center from fill face=(" + (center[0] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "," + (center[1] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "," + (center[2] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + ")");
                return true;
            }
            center = ((planeFrame != null) ? planeFrame.ProjectToPlane(candidate.FallbackCenter) : candidate.FallbackCenter);
            if (IsPoint(center))
            {
                return true;
            }
            Debug.WriteLine("[REPAIR HOLE] loop " + candidate.Index + " projected loop center failed.");
            return false;
        }

        private void PreserveRepairBoundaryEdges(IEnumerable<RepairHoleLoopCandidate> candidates)
        {
            // Inserting the earlier reference surfaces can rebuild the part.
            // Keep the original rim entities live for later loops and wall lookup.
            foreach (RepairHoleLoopCandidate candidate in candidates)
            {
                for (int i = 0; i < candidate.Edges.Count; i++)
                {
                    try
                    {
                        if (candidate.Edges[i] is Entity edge && !edge.IsSafe &&
                            edge.GetSafeEntity() is Edge safeEdge)
                        {
                            candidate.Edges[i] = safeEdge;
                        }
                    }
                    catch (Exception ex) when (ex is COMException || ex is InvalidComObjectException)
                    {
                        Debug.WriteLine("[REPAIR HOLE] Could not retain edge of loop #" + candidate.Index + ": " + ex.Message);
                    }
                }
            }
        }

        private bool TryCreateRepairFillSurface(ModelDoc2 model, RepairHoleLoopCandidate candidate, out Feature surface)
        {
            surface = null;
            List<Edge> edges = candidate.Edges;
            var boundarySamples = new List<double[]>();
            const int samplesPerEdge = 9;
            for (int i = 0; i < edges.Count; i++)
            {
                try
                {
                    List<double[]> samples = SampleRepairEdge(edges[i], samplesPerEdge, allowBoxFallback: false);
                    if (samples.Count == samplesPerEdge && samples.All(IsFinitePoint))
                    {
                        boundarySamples.AddRange(samples);
                        continue;
                    }
                }
                catch (Exception ex) when (ex is COMException || ex is InvalidComObjectException)
                {
                    Debug.WriteLine("[REPAIR HOLE] Could not sample repair boundary edge: " + ex.Message);
                }

                Debug.WriteLine("[REPAIR HOLE] loop #" + candidate.Index + ": unable to read the actual curve of boundary edge " + (i + 1));
                return false;
            }

            FeatureManager featureManager = model.FeatureManager;
            object[] boundary = edges.Cast<object>().ToArray();
            DispatchWrapper[] dispatchBoundary = edges.Select(edge => new DispatchWrapper(edge)).ToArray();
            int[] contact = Enumerable.Repeat((int)swContactType_e.swContact, edges.Count).ToArray();
            var attempts = new (string Name, Func<Feature> Insert)[] {
                ("Fill selected edges", () => SelectCompleteRepairBoundary(model, edges, 0) ? featureManager.InsertFillSurface(2) : null),
                ("Fill edge array", () => featureManager.InsertFillSurface2(2, 0, boundary, null, null, null)),
                ("Fill dispatch array", () => featureManager.InsertFillSurface2(2, 0, dispatchBoundary, null, null, null)),
                ("Fill marked contact edges", () => SelectCompleteRepairBoundary(model, edges, 1)
                    ? featureManager.InsertFillSurface2(2, 0, dispatchBoundary, contact, null, null)
                    : null),
                ("Fill marked edges", () => SelectCompleteRepairBoundary(model, edges, 1) ? featureManager.InsertFillSurface(2) : null),
                ("Planar Surface", () => InsertRepairPlanarSurface(model, edges))
            };

            foreach (var attempt in attempts)
            {
                try
                {
                    model.ClearSelection2(All: true);
                    surface = attempt.Insert();
                    if (surface != null && CoversRepairBoundary(surface, boundarySamples))
                    {
                        Debug.WriteLine("[REPAIR HOLE] loop #" + candidate.Index + ": " + attempt.Name
                            + " accepted; " + edges.Count + " boundary edges verified.");
                        return true;
                    }

                    Debug.WriteLine("[REPAIR HOLE] loop #" + candidate.Index + ": " + attempt.Name
                        + (surface == null ? " returned no feature." : " did not cover the full boundary."));
                }
                catch (Exception ex) when (ex is COMException || ex is InvalidComObjectException)
                {
                    Debug.WriteLine("[REPAIR HOLE] loop #" + candidate.Index + ": " + attempt.Name + " failed: " + ex.Message);
                }
                finally
                {
                    model.ClearSelection2(All: true);
                }

                if (surface != null)
                {
                    // Never continue with another patch while a rejected feature
                    // is still present. Return it to the caller for batch cleanup.
                    if (!DiscardRejectedRepairSurface(model, surface))
                    {
                        return false;
                    }
                    surface = null;
                }
            }

            return false;
        }

        private bool SelectCompleteRepairBoundary(ModelDoc2 model, List<Edge> edges, int mark)
        {
            var selection = (SelectionMgr)model.SelectionManager;
            SelectData data = selection.CreateSelectData();
            data.Mark = mark;
            for (int i = 0; i < edges.Count; i++)
            {
                if (!(edges[i] is Entity edge) || !edge.Select4(i != 0, data))
                {
                    Debug.WriteLine("[REPAIR HOLE] boundary edge " + (i + 1) + "/" + edges.Count
                        + " failed to select, mark=" + mark);
                    return false;
                }
            }

            int selected = selection.GetSelectedObjectCount2(mark);
            if (selected != edges.Count || selection.GetSelectedObjectCount2(-1) != edges.Count)
            {
                Debug.WriteLine("[REPAIR HOLE] incomplete boundary selection: " + selected + "/" + edges.Count
                    + ", mark=" + mark);
                return false;
            }
            return true;
        }

        private Feature InsertRepairPlanarSurface(ModelDoc2 model, List<Edge> edges)
        {
            if (!SelectCompleteRepairBoundary(model, edges, 1))
            {
                return null;
            }

            // The edges come from one inner loop of the selected planar face.
            // This creates a reference surface linked to those same model edges.
            var extension = model.Extension;
            Feature previous = extension.GetLastFeatureAdded();
            if (!model.InsertPlanarRefSurface())
            {
                return null;
            }

            Feature added = extension.GetLastFeatureAdded();
            return added != null && !AreSameEntities(previous, added) ? added : null;
        }

        private bool CoversRepairBoundary(Feature feature, List<double[]> boundarySamples)
        {
            List<Face2> faces = GetFeatureFaces(feature);
            if (faces.Count != 1)
            {
                return false;
            }

            Face2 patch = faces[0];
            var body = patch.GetBody() as Body2;
            if (body == null || body.GetType() != (int)swBodyType_e.swSheetBody || patch.GetLoopCount() != 1)
            {
                return false;
            }

            // Closest point is evaluated on the trimmed face. Probe each rim
            // segment so a feature spanning only part of the opening is rejected.
            const double boundaryToleranceM = 0.000005; // 0.005 mm
            foreach (double[] point in boundarySamples)
            {
                double[] closest = patch.GetClosestPointOn(point[0], point[1], point[2]) as double[];
                if (!IsFinitePoint(closest) || Distance(point, closest) > boundaryToleranceM)
                {
                    return false;
                }
            }
            return true;
        }

        private static bool IsFinitePoint(double[] point)
        {
            return point != null && point.Length >= 3 &&
                !double.IsNaN(point[0]) && !double.IsInfinity(point[0]) &&
                !double.IsNaN(point[1]) && !double.IsInfinity(point[1]) &&
                !double.IsNaN(point[2]) && !double.IsInfinity(point[2]);
        }

        private bool DiscardRejectedRepairSurface(ModelDoc2 model, Feature surface)
        {
            try
            {
                return surface.Select2(false, 0) && model.Extension.DeleteSelection2(0);
            }
            catch (Exception ex) when (ex is COMException || ex is InvalidComObjectException)
            {
                Debug.WriteLine("[REPAIR HOLE] Could not remove rejected surface: " + ex.Message);
                return false;
            }
            finally
            {
                model.ClearSelection2(All: true);
            }
        }

        private bool TryGetRepairFillSurfaceCenter(Feature fillFeature, FacePlaneFrame planeFrame, out double[] center)
        {
            center = null;
            List<Face2> featureFaces = GetFeatureFaces(fillFeature);
            foreach (Face2 item in featureFaces)
            {
                if (TryGetFaceTessellationCentroid(item, out center))
                {
                    return true;
                }
                if (planeFrame != null && TryGetFaceBoxCenter(item, planeFrame, out center))
                {
                    return true;
                }
            }
            return false;
        }

        private List<Face2> GetFeatureFaces(Feature feature)
        {
            List<Face2> list = new List<Face2>();
            if (feature == null)
            {
                return list;
            }
            object obj = null;
            try
            {
                obj = feature.GetFaces();
            }
            catch
            {
            }
            if (!(obj is Array array))
            {
                return list;
            }
            foreach (object item2 in array)
            {
                if (item2 is Face2 item)
                {
                    list.Add(item);
                    continue;
                }
                try
                {
                    Face2 face = (item2 as Face2) ?? (item2 as Face2);
                    if (face != null)
                    {
                        list.Add(face);
                    }
                }
                catch
                {
                }
            }
            return list;
        }

        private bool TryGetFaceTessellationCentroid(Face2 face, out double[] center)
        {
            center = null;
            if (face == null)
            {
                return false;
            }
            List<double> list = new List<double>();
            try
            {
                if (face.GetTessTriangles(NoConversion: true) is Array array)
                {
                    foreach (object item in array)
                    {
                        if (item != null)
                        {
                            list.Add(Convert.ToDouble(item, CultureInfo.InvariantCulture));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE] tessellation centroid failed: " + ex.Message);
            }
            if (list.Count < 9)
            {
                return false;
            }
            double num = 0.0;
            double[] array2 = new double[3];
            for (int i = 0; i + 8 < list.Count; i += 9)
            {
                double[] array3 = new double[3]
                {
                list[i],
                list[i + 1],
                list[i + 2]
                };
                double[] array4 = new double[3]
                {
                list[i + 3],
                list[i + 4],
                list[i + 5]
                };
                double[] array5 = new double[3]
                {
                list[i + 6],
                list[i + 7],
                list[i + 8]
                };
                double[] left = Subtract(array4, array3);
                double[] right = Subtract(array5, array3);
                double num2 = Length(Cross(left, right)) * 0.5;
                if (!(num2 <= 1E-12))
                {
                    double[] vector = Scale(Add(Add(array3, array4), array5), 1.0 / 3.0);
                    array2 = Add(array2, Scale(vector, num2));
                    num += num2;
                }
            }
            if (num <= 1E-12)
            {
                return false;
            }
            center = Scale(array2, 1.0 / num);
            return true;
        }

        private bool TryGetFaceBoxCenter(Face2 face, FacePlaneFrame planeFrame, out double[] center)
        {
            center = null;
            if (face == null || planeFrame == null)
            {
                return false;
            }
            double[] array = null;
            try
            {
                array = face.GetBox() as double[];
            }
            catch
            {
            }
            if (array == null || array.Length < 6)
            {
                return false;
            }
            double[][] array2 = new double[4][]
            {
            new double[3]
            {
                array[0],
                array[1],
                array[2]
            },
            new double[3]
            {
                array[3],
                array[4],
                array[5]
            },
            new double[3]
            {
                array[0],
                array[4],
                array[2]
            },
            new double[3]
            {
                array[3],
                array[1],
                array[5]
            }
            };
            double num = double.MaxValue;
            double num2 = double.MinValue;
            double num3 = double.MaxValue;
            double num4 = double.MinValue;
            double num5 = 0.0;
            int num6 = 0;
            double[][] array3 = array2;
            foreach (double[] left in array3)
            {
                double[] left2 = Subtract(left, planeFrame.Origin);
                double val = Dot(left2, planeFrame.AxisU);
                double val2 = Dot(left2, planeFrame.AxisV);
                double num7 = Dot(left2, planeFrame.Normal);
                num = Math.Min(num, val);
                num2 = Math.Max(num2, val);
                num3 = Math.Min(num3, val2);
                num4 = Math.Max(num4, val2);
                num5 += num7;
                num6++;
            }
            if (num6 == 0)
            {
                return false;
            }
            center = planeFrame.ToModel((num + num2) * 0.5, (num3 + num4) * 0.5, num5 / (double)num6);
            return true;
        }

        private void CleanupFailedRepairHole(
            ModelDoc2 model,
            Feature deleteFillBodiesFeature,
            List<Feature> repairPointFeatures,
            List<Feature> temporaryFillFeatures)
        {
            if (model == null)
            {
                return;
            }

            try
            {
                model.ClearSelection2(All: true);

                if (deleteFillBodiesFeature != null)
                {
                    TryDeleteRepairFeature(
                        model,
                        deleteFillBodiesFeature,
                        includeAbsorbed: true);
                }

                // Delete reference points BEFORE deleting the fill surfaces
                // because RH-P depends on Fill Surface geometry.
                DeleteTemporaryRepairFillFeatures(
                    model,
                    repairPointFeatures);

                DeleteTemporaryRepairFillFeatures(
                    model,
                    temporaryFillFeatures);

                try
                {
                    model.EditRebuild3();
                }
                catch
                {
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine(
                    "[REPAIR HOLE] cleanup failed: "
                    + ex.GetType().Name
                    + " - "
                    + ex.Message);
            }
            finally
            {
                try
                {
                    model.ClearSelection2(All: true);
                }
                catch
                {
                }
            }
        }

        private void DeleteTemporaryRepairFillFeatures(ModelDoc2 model, List<Feature> features)
        {
            if (model == null || features == null || features.Count == 0)
            {
                return;
            }
            try
            {
                model.ClearSelection2(All: true);
                bool flag = false;
                foreach (Feature feature in features)
                {
                    if (feature != null && SelectFeatureWithMark(feature, flag, 0))
                    {
                        flag = true;
                    }
                }
                if (flag)
                {
                    model.EditDelete();
                    Debug.WriteLine("[REPAIR HOLE] deleted temporary fill surfaces=" + features.Count);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE] delete temporary fill surfaces failed: " + ex.Message);
            }
            finally
            {
                model.ClearSelection2(All: true);
            }
        }

        private List<Feature> TryCreateRepairReferencePoints(ModelDoc2 model, List<Feature> fillFeatures)
        {
            List<Feature> list = new List<Feature>();
            if (model == null || fillFeatures == null || fillFeatures.Count == 0)
            {
                return list;
            }
            int num = 0;
            foreach (Feature fillFeature in fillFeatures)
            {
                num++;
                Feature item = TryCreateRepairReferencePoint(model, fillFeature, num);
                list.Add(item);
            }
            Debug.WriteLine("[REPAIR HOLE] reference point features=" + list.Count((Feature p) => p != null) + "/" + fillFeatures.Count);
            return list;
        }

        private Feature TryCreateRepairReferencePoint(ModelDoc2 model, Feature fillFeature, int index)
        {
            if (model == null || fillFeature == null)
            {
                return null;
            }
            List<Face2> featureFaces = GetFeatureFaces(fillFeature);
            foreach (Face2 item in featureFaces)
            {
                try
                {
                    model.ClearSelection2(All: true);
                    bool flag = SelectFace(item, append: false);
                    Debug.WriteLine("[REPAIR HOLE] reference point face selected=" + flag + ", index=" + index);
                    if (flag)
                    {
                        object raw = model.FeatureManager.InsertReferencePoint(4, 0, 0.01, 1);
                        Feature feature = ExtractFirstFeature(raw);
                        if (feature != null)
                        {
                            feature.Name = "RH-P" + index;
                            Debug.WriteLine("[REPAIR HOLE] reference point feature=" + SafeFeatureName(feature));
                            return feature;
                        }
                        Debug.WriteLine("[REPAIR HOLE] InsertReferencePoint returned no feature. index=" + index);
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("[REPAIR HOLE] create reference point failed. index=" + index + ", " + ex.GetType().Name + " - " + ex.Message);
                }
                finally
                {
                    model.ClearSelection2(All: true);
                }
            }
            return null;
        }

        private Feature ExtractFirstFeature(object raw)
        {
            if (raw == null)
            {
                return null;
            }
            if (raw is Feature result)
            {
                return result;
            }
            if (raw is Array array)
            {
                foreach (object item in array)
                {
                    if (item is Feature result2)
                    {
                        return result2;
                    }
                }
            }
            try
            {
                return raw as Feature;
            }
            catch
            {
                return null;
            }
        }

        private Feature TryCreateRepairCenterSketch(ModelDoc2 model, List<double[]> centers)
        {
            if (model == null || centers == null || centers.Count == 0)
            {
                return null;
            }
            try
            {
                model.ClearSelection2(All: true);
                model.SketchManager.Insert3DSketch(UpdateEditRebuild: true);
                Sketch activeSketch = GetActiveSketch(model);
                int num = 0;
                foreach (double[] center in centers)
                {
                    if (IsPoint(center))
                    {
                        SketchPoint sketchPoint = model.SketchManager.CreatePoint(center[0], center[1], center[2]);
                        if (sketchPoint != null)
                        {
                            num++;
                        }
                    }
                }
                Feature sketchFeature = GetSketchFeature(model, activeSketch);
                if (sketchFeature != null)
                {
                    sketchFeature.Name = "RH-Pts";
                }
                model.SketchManager.Insert3DSketch(UpdateEditRebuild: true);
                Debug.WriteLine("[REPAIR HOLE] center sketch points=" + num);
                return sketchFeature;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE] create center sketch failed: " + ex.GetType().Name + " - " + ex.Message);
                try
                {
                    model.SketchManager.Insert3DSketch(UpdateEditRebuild: true);
                }
                catch
                {
                }
                return null;
            }
            finally
            {
                model.ClearSelection2(All: true);
            }
        }

        private Feature TryInsertDeleteBodyForRepairFillSurfaces(ModelDoc2 model, List<Feature> fillFeatures)
        {
            if (model == null || fillFeatures == null || fillFeatures.Count == 0)
            {
                return null;
            }
            Feature deleteBodyFeature = null;
            List<Body2> list = new List<Body2>();
            foreach (Feature fillFeature in fillFeatures)
            {
                foreach (Face2 featureFace in GetFeatureFaces(fillFeature))
                {
                    Body2 body = null;
                    try
                    {
                        body = featureFace.GetBody() as Body2;
                    }
                    catch
                    {
                        body = null;
                    }
                    if (body != null && !list.Contains(body))
                    {
                        list.Add(body);
                    }
                }
            }
            if (list.Count == 0)
            {
                Debug.WriteLine("[REPAIR HOLE] delete body skipped: no surface bodies from fill surfaces.");
                return null;
            }
            try
            {
                model.ClearSelection2(All: true);
                bool flag = false;
                foreach (Body2 item in list)
                {
                    if (TrySelectBody(item, flag))
                    {
                        flag = true;
                    }
                }
                Debug.WriteLine("[REPAIR HOLE] delete body selected=" + flag + ", bodies=" + list.Count);
                if (flag)
                {
                    if (model.FeatureManager.InsertDeleteBody2(false) is Feature feature)
                    {
                        feature.Name = "RH-DelSurf";
                        deleteBodyFeature = feature;
                        Debug.WriteLine("[REPAIR HOLE] delete fill surface body feature=" + SafeFeatureName(feature));
                    }
                    else
                    {
                        Debug.WriteLine("[REPAIR HOLE] InsertDeleteBody2 returned null.");
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE] delete fill surface body failed: " + ex.GetType().Name + " - " + ex.Message);
            }
            finally
            {
                model.ClearSelection2(All: true);
            }
            return deleteBodyFeature;
        }

        private void TryGroupRepairHoleReferenceFeatures(
            ModelDoc2 model,
            List<Feature> fillFeatures,
            List<Feature> pointFeatures,
            double diameterM,
            int holeCount)
        {
            if (model == null)
            {
                return;
            }

            List<Feature> features = new List<Feature>();
            AddUniqueRepairReferenceFeatures(features, fillFeatures);
            AddUniqueRepairReferenceFeatures(features, pointFeatures);
            if (features.Count == 0)
            {
                return;
            }

            try
            {
                model.ClearSelection2(All: true);
                bool append = false;
                int selectedCount = 0;
                foreach (Feature feature in features)
                {
                    try
                    {
                        if (feature != null && feature.Select2(append, 0))
                        {
                            append = true;
                            selectedCount++;
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine("[REPAIR HOLE] select reference feature failed: " + ex.Message);
                    }
                }

                if (selectedCount == 0)
                {
                    Debug.WriteLine("[REPAIR HOLE] reference folder skipped: no feature selected.");
                    return;
                }

                Feature folder = model.FeatureManager.InsertFeatureTreeFolder2(
                    (int)swFeatureTreeFolderType_e.swFeatureTreeFolder_Containing);
                if (folder == null)
                {
                    Debug.WriteLine("[REPAIR HOLE] InsertFeatureTreeFolder2 returned null. selected=" + selectedCount);
                    return;
                }

                double diameterMm = diameterM * 1000.0;
                string baseName = "RH-REF Ø" + diameterMm.ToString("0.###", CultureInfo.InvariantCulture)
                    + " x" + Math.Max(1, holeCount).ToString(CultureInfo.InvariantCulture);
                folder.Name = MakeUniqueFeatureName(model, baseName);
                model.FeatureManager.UpdateFeatureTree();
                TryCollapseRepairHoleFeatureFolder(model, SafeFeatureName(folder));
                Debug.WriteLine("[REPAIR HOLE] reference folder=" + SafeFeatureName(folder)
                    + ", features=" + selectedCount);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE] create reference folder failed: "
                    + ex.GetType().Name + " - " + ex.Message);
            }
            finally
            {
                model.ClearSelection2(All: true);
            }
        }

        private void AddUniqueRepairReferenceFeatures(List<Feature> target, List<Feature> source)
        {
            if (target == null || source == null)
            {
                return;
            }

            foreach (Feature feature in source)
            {
                if (feature == null)
                {
                    continue;
                }

                string featureName = SafeFeatureName(feature);
                bool exists = target.Any(item => string.Equals(
                    SafeFeatureName(item), featureName, StringComparison.OrdinalIgnoreCase));
                if (!exists)
                {
                    target.Add(feature);
                }
            }
        }

        private void TryCollapseRepairHoleFeatureFolder(ModelDoc2 model, string folderName)
        {
            if (model == null || string.IsNullOrWhiteSpace(folderName))
            {
                return;
            }

            try
            {
                for (int pane = (int)swFeatMgrPane_e.swFeatMgrPaneTop;
                    pane <= (int)swFeatMgrPane_e.swFeatMgrPaneBottom;
                    pane++)
                {
                    TreeControlItem root = model.FeatureManager.GetFeatureTreeRootItem2(pane);
                    TreeControlItem folderItem = FindRepairHoleTreeItem(root, folderName);
                    if (folderItem != null)
                    {
                        folderItem.Expanded = false;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE] collapse reference folder failed: " + ex.Message);
            }
        }

        private TreeControlItem FindRepairHoleTreeItem(TreeControlItem node, string featureName)
        {
            if (node == null)
            {
                return null;
            }

            Feature feature = node.Object as Feature;
            if ((feature != null && string.Equals(SafeFeatureName(feature), featureName, StringComparison.OrdinalIgnoreCase)) ||
                string.Equals(node.Text, featureName, StringComparison.OrdinalIgnoreCase))
            {
                return node;
            }

            TreeControlItem child = node.GetFirstChild();
            while (child != null)
            {
                TreeControlItem found = FindRepairHoleTreeItem(child, featureName);
                if (found != null)
                {
                    return found;
                }
                child = child.GetNext();
            }

            return null;
        }

        private bool TrySelectBody(Body2 body, bool append)
        {
            if (body == null)
            {
                return false;
            }
            ModelDoc2 modelDoc = swApp?.ActiveDoc as ModelDoc2;
            SelectData selectData = null;
            try
            {
                selectData = ((modelDoc?.SelectionManager is SelectionMgr selectionMgr) ? selectionMgr.CreateSelectData() : null);
                if (selectData != null)
                {
                    selectData.Mark = 0;
                }
            }
            catch
            {
                selectData = null;
            }
            try
            {
                if (body.Select2(append, selectData))
                {
                    return true;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE] body Select2(data) failed: " + ex.GetType().Name + " - " + ex.Message);
            }
            try
            {
                if (body.Select2(append, null))
                {
                    return true;
                }
            }
            catch (Exception ex2)
            {
                Debug.WriteLine("[REPAIR HOLE] body Select2(mark) failed: " + ex2.GetType().Name + " - " + ex2.Message);
            }
            string text = "";
            try
            {
                text = body.Name ?? "";
            }
            catch
            {
                text = "";
            }
            if (!string.IsNullOrWhiteSpace(text) && modelDoc != null)
            {
                try
                {
                    bool flag = modelDoc.Extension.SelectByID2(text, "SURFACEBODY", 0.0, 0.0, 0.0, append, 0, null, 0);
                    Debug.WriteLine("[REPAIR HOLE] SelectByID2 SURFACEBODY name=" + text + ", selected=" + flag);
                    if (flag)
                    {
                        return true;
                    }
                }
                catch (Exception ex3)
                {
                    Debug.WriteLine("[REPAIR HOLE] SelectByID2 SURFACEBODY failed: " + ex3.GetType().Name + " - " + ex3.Message);
                }
            }
            return false;
        }

        private List<double[]> SampleRepairEdge(Edge edge, int count, bool allowBoxFallback = true)
        {
            List<double[]> list = new List<double[]>();
            if (edge?.GetCurve() is Curve curve)
            {
                double Start = 0.0;
                double End = 0.0;
                bool flag = false;
                try
                {
                    CurveParamData curveParams = edge.GetCurveParams3();
                    if (curveParams != null)
                    {
                        Start = curveParams.UMinValue;
                        End = curveParams.UMaxValue;
                        flag = Math.Abs(End - Start) > 1E-09;
                    }
                }
                catch
                {
                }
                if (!flag)
                {
                    try
                    {
                        flag = curve.GetEndParams(out Start, out End, out var _, out var _) && Math.Abs(End - Start) > 1E-09;
                    }
                    catch
                    {
                    }
                }
                if (flag && count >= 2)
                {
                    for (int i = 0; i < count; i++)
                    {
                        double num = (double)i / (double)(count - 1);
                        double parameter = Start + (End - Start) * num;
                        try
                        {
                            double[] array = curve.Evaluate(parameter) as double[];
                            if (IsPoint(array))
                            {
                                list.Add(new double[3]
                                {
                                array[0],
                                array[1],
                                array[2]
                                });
                            }
                        }
                        catch
                        {
                        }
                    }
                }
            }
            if (allowBoxFallback && list.Count == 0)
            {
                list.AddRange(GetRepairEdgeBoxPoints(edge));
            }
            Debug.WriteLine("[REPAIR HOLE] SampleRepairEdge points=" + list.Count);
            return list;
        }

        private List<double[]> GetRepairEdgeBoxPoints(Edge edge)
        {
            List<double[]> list = new List<double[]>();
            if (edge == null)
            {
                return list;
            }
            double[] start = null;
            double[] end = null;
            try
            {
                start = (edge.GetStartVertex() as Vertex)?.GetPoint() as double[];
                end = (edge.GetEndVertex() as Vertex)?.GetPoint() as double[];
            }
            catch
            {
            }
            if (start == null || end == null || start.Length < 3 || end.Length < 3)
            {
                return list;
            }
            double num = Math.Min(start[0], end[0]);
            double num2 = Math.Min(start[1], end[1]);
            double num3 = Math.Min(start[2], end[2]);
            double num4 = Math.Max(start[0], end[0]);
            double num5 = Math.Max(start[1], end[1]);
            double num6 = Math.Max(start[2], end[2]);
            list.Add(new double[3] { num, num2, num3 });
            list.Add(new double[3] { num4, num5, num6 });
            list.Add(new double[3] { num, num5, num3 });
            list.Add(new double[3] { num4, num2, num6 });
            return list;
        }

        private FacePlaneFrame CreateFacePlaneFrame(Face2 face)
        {
            if (!(face?.GetSurface() is Surface surface))
            {
                return null;
            }
            try
            {
                if (!surface.IsPlane())
                {
                    return null;
                }
                if (!(surface.PlaneParams is double[] array) || array.Length < 6)
                {
                    return null;
                }
                double[] origin = new double[3]
                {
                array[3],
                array[4],
                array[5]
                };
                // ISurface.PlaneParams stores the normal before the root point.
                double[] array2 = Normalize(new double[3]
                {
                array[0],
                array[1],
                array[2]
                });
                if (array2 == null)
                {
                    return null;
                }
                double[] left = ((!(Math.Abs(array2[0]) < 0.9)) ? new double[3] { 0.0, 1.0, 0.0 } : new double[3] { 1.0, 0.0, 0.0 });
                double[] array3 = Normalize(Cross(left, array2));
                if (array3 == null)
                {
                    return null;
                }
                double[] array4 = Normalize(Cross(array2, array3));
                if (array4 == null)
                {
                    return null;
                }
                return new FacePlaneFrame
                {
                    Origin = origin,
                    Normal = array2,
                    AxisU = array3,
                    AxisV = array4
                };
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE] CreateFacePlaneFrame failed: " + ex.Message);
                return null;
            }
        }

        private bool TryGetLoopCenter(List<double[]> points, List<double[]> circleCenters, FacePlaneFrame planeFrame, out double[] center, out double width, out double height)
        {
            center = null;
            width = 0.0;
            height = 0.0;
            if (points == null || points.Count == 0)
            {
                return false;
            }
            if (planeFrame != null && TryGetLoopCenterOnFacePlane(points, circleCenters, planeFrame, out center, out width, out height))
            {
                return true;
            }
            double num = double.MaxValue;
            double num2 = double.MaxValue;
            double num3 = double.MaxValue;
            double num4 = double.MinValue;
            double num5 = double.MinValue;
            double num6 = double.MinValue;
            foreach (double[] point in points)
            {
                if (IsPoint(point))
                {
                    num = Math.Min(num, point[0]);
                    num2 = Math.Min(num2, point[1]);
                    num3 = Math.Min(num3, point[2]);
                    num4 = Math.Max(num4, point[0]);
                    num5 = Math.Max(num5, point[1]);
                    num6 = Math.Max(num6, point[2]);
                }
            }
            if (num == double.MaxValue)
            {
                return false;
            }
            double num7 = num4 - num;
            double num8 = num5 - num2;
            double num9 = num6 - num3;
            double[] array = new double[3] { num7, num8, num9 };
            Array.Sort(array);
            width = array[2];
            height = array[1];
            if (circleCenters != null && circleCenters.Count > 0)
            {
                double[] array2 = new double[3];
                int num10 = 0;
                foreach (double[] circleCenter in circleCenters)
                {
                    if (IsPoint(circleCenter))
                    {
                        array2 = Add(array2, circleCenter);
                        num10++;
                    }
                }
                if (num10 > 0)
                {
                    center = Scale(array2, 1.0 / (double)num10);
                    return true;
                }
            }
            center = new double[3]
            {
            (num + num4) * 0.5,
            (num2 + num5) * 0.5,
            (num3 + num6) * 0.5
            };
            return true;
        }

        private bool TryGetLoopCenterOnFacePlane(List<double[]> points, List<double[]> circleCenters, FacePlaneFrame planeFrame, out double[] center, out double width, out double height)
        {
            center = null;
            width = 0.0;
            height = 0.0;
            if (points == null || planeFrame == null)
            {
                return false;
            }
            double num = double.MaxValue;
            double num2 = double.MinValue;
            double num3 = double.MaxValue;
            double num4 = double.MinValue;
            double num5 = 0.0;
            int num6 = 0;
            foreach (double[] point in points)
            {
                if (IsPoint(point))
                {
                    double[] left = Subtract(point, planeFrame.Origin);
                    double val = Dot(left, planeFrame.AxisU);
                    double val2 = Dot(left, planeFrame.AxisV);
                    double num7 = Dot(left, planeFrame.Normal);
                    num = Math.Min(num, val);
                    num2 = Math.Max(num2, val);
                    num3 = Math.Min(num3, val2);
                    num4 = Math.Max(num4, val2);
                    num5 += num7;
                    num6++;
                }
            }
            if (num6 == 0 || num == double.MaxValue)
            {
                return false;
            }
            width = num2 - num;
            height = num4 - num3;
            if (circleCenters != null && circleCenters.Count > 0)
            {
                double[] array = new double[3];
                int num8 = 0;
                foreach (double[] circleCenter in circleCenters)
                {
                    if (IsPoint(circleCenter))
                    {
                        array = Add(array, circleCenter);
                        num8++;
                    }
                }
                if (num8 > 0)
                {
                    center = planeFrame.ProjectToPlane(Scale(array, 1.0 / (double)num8));
                    return true;
                }
            }
            double u = (num + num2) * 0.5;
            double v = (num3 + num4) * 0.5;
            double w = num5 / (double)num6;
            center = planeFrame.ToModel(u, v, w);
            return true;
        }


        private double GetRepairLoopPerimeter(List<Edge> edges)
        {
            double perimeter = 0.0;
            if (edges == null)
            {
                return perimeter;
            }
            foreach (Edge edge in edges)
            {
                List<double[]> points = SampleRepairEdge(edge, 65);
                for (int i = 1; i < points.Count; i++)
                {
                    if (IsPoint(points[i - 1]) && IsPoint(points[i]))
                    {
                        perimeter += Distance(points[i - 1], points[i]);
                    }
                }
            }
            return perimeter;
        }


        private double[] GetRepairLoopMajorDirection(
            List<double[]> points,
            FacePlaneFrame planeFrame,
            double width,
            double height)
        {
            if (planeFrame == null)
            {
                return null;
            }
            if (points == null || points.Count < 2)
            {
                return (width >= height) ? planeFrame.AxisU : planeFrame.AxisV;
            }

            double meanU = 0.0;
            double meanV = 0.0;
            int count = 0;
            foreach (double[] point in points)
            {
                if (!IsPoint(point))
                {
                    continue;
                }
                double[] delta = Subtract(point, planeFrame.Origin);
                meanU += Dot(delta, planeFrame.AxisU);
                meanV += Dot(delta, planeFrame.AxisV);
                count++;
            }
            if (count < 2)
            {
                return (width >= height) ? planeFrame.AxisU : planeFrame.AxisV;
            }
            meanU /= count;
            meanV /= count;

            double covarianceU = 0.0;
            double covarianceV = 0.0;
            double covarianceUv = 0.0;
            foreach (double[] point2 in points)
            {
                if (!IsPoint(point2))
                {
                    continue;
                }
                double[] delta2 = Subtract(point2, planeFrame.Origin);
                double u = Dot(delta2, planeFrame.AxisU) - meanU;
                double v = Dot(delta2, planeFrame.AxisV) - meanV;
                covarianceU += u * u;
                covarianceV += v * v;
                covarianceUv += u * v;
            }

            double angle = 0.5 * Math.Atan2(2.0 * covarianceUv, covarianceU - covarianceV);
            double[] direction = Add(
                Scale(planeFrame.AxisU, Math.Cos(angle)),
                Scale(planeFrame.AxisV, Math.Sin(angle)));
            return Normalize(direction) ?? ((width >= height) ? planeFrame.AxisU : planeFrame.AxisV);
        }

        private double[] GetRepairLooseDirection(
            SelectionInfo selection,
            FacePlaneFrame planeFrame)
        {
            if (selection != null
                && TryGetEdgeGeometry(selection.Edge, out var edgeGeometry)
                && IsPoint(edgeGeometry.Direction))
            {
                double[] normal = planeFrame?.Normal;
                double[] direction = edgeGeometry.Direction;
                if (IsPoint(normal))
                {
                    direction = Subtract(direction, Scale(normal, Dot(direction, normal)));
                }
                direction = Normalize(direction);
                if (direction != null)
                {
                    Debug.WriteLine("[REPAIR HOLE] loose direction from selected edge=" + FormatRepairVector(direction));
                    return direction;
                }
            }

            double[] fallback = planeFrame?.AxisU ?? new double[3] { 1.0, 0.0, 0.0 };
            Debug.WriteLine("[REPAIR HOLE] loose direction fallback=" + FormatRepairVector(fallback));
            return fallback;
        }

        private string FormatRepairVector(double[] vector)
        {
            if (!IsPoint(vector))
            {
                return "<null>";
            }
            return "("
                + vector[0].ToString("0.####", CultureInfo.InvariantCulture) + ","
                + vector[1].ToString("0.####", CultureInfo.InvariantCulture) + ","
                + vector[2].ToString("0.####", CultureInfo.InvariantCulture) + ")";
        }

        private Feature CreateRepairLooseCuts(
            ModelDoc2 model,
            Face2 face,
            List<double[]> centers,
            List<double[]> directions,
            List<Feature> repairPointFeatures,
            LooseSize size,
            double depthM,
            out int slotCount)
        {
            slotCount = 0;
            if (model == null || face == null || centers == null || centers.Count == 0
                || size == null || depthM <= 1E-06)
            {
                Debug.WriteLine("[REPAIR HOLE] CreateRepairLooseCuts invalid input.");
                return null;
            }

            FacePlaneFrame planeFrame = CreateFacePlaneFrame(face);
            if (planeFrame == null)
            {
                Debug.WriteLine("[REPAIR HOLE] CreateRepairLooseCuts cannot create face frame.");
                return null;
            }

            model.ClearSelection2(All: true);
            if (!SelectFace(face, append: false))
            {
                Debug.WriteLine("[REPAIR HOLE] CreateRepairLooseCuts cannot select face.");
                return null;
            }

            model.SketchManager.InsertSketch(UpdateEditRebuild: true);
            for (int index = 0; index < centers.Count; index++)
            {
                double[] center = ProjectRepairPointToSketchPlane(planeFrame, centers[index]);
                if (!IsPoint(center))
                {
                    Debug.WriteLine("[REPAIR HOLE] loose slot " + (index + 1) + " skipped: invalid center.");
                    continue;
                }

                double[] direction = (directions != null && index < directions.Count)
                    ? directions[index]
                    : planeFrame.AxisU;
                if (IsPoint(direction))
                {
                    direction = Subtract(
                        direction,
                        Scale(planeFrame.Normal, Dot(direction, planeFrame.Normal)));
                }
                direction = Normalize(direction) ?? planeFrame.AxisU;

                Sketch activeSketchBefore = GetActiveSketch(model);
                int segmentCountBefore = GetSketchSegments(activeSketchBefore).Count;
                SketchPoint slotCenterPoint;
                bool slotApiCreated = CreateLooseSlot(
                    model,
                    new HolePoint { X = center[0], Y = center[1], Z = center[2] },
                    direction,
                    planeFrame.Normal,
                    size,
                    out slotCenterPoint);
                Sketch activeSketchAfter = GetActiveSketch(model);
                int segmentCountAfter = GetSketchSegments(activeSketchAfter).Count;
                bool created = slotApiCreated || segmentCountAfter >= segmentCountBefore + 4;
                if (created)
                {
                    slotCount++;
                    Feature pointFeature = (repairPointFeatures != null && index < repairPointFeatures.Count)
                        ? repairPointFeatures[index]
                        : null;
                    TryConstrainRepairSlotCenterToReferencePoint(
                        model,
                        slotCenterPoint,
                        pointFeature,
                        index + 1);
                }
                Debug.WriteLine("[REPAIR HOLE] loose slot " + (index + 1)
                    + ". centerMm=("
                    + (center[0] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + ","
                    + (center[1] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + ","
                    + (center[2] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + ")"
                    + ", direction=" + FormatRepairVector(direction)
                    + ", sizeMm=" + (size.WidthM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                    + "x" + (size.LengthM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                    + ", segments=" + segmentCountBefore + "->" + segmentCountAfter
                    + ", centerHandle=" + (slotCenterPoint != null)
                    + ", created=" + created);
            }

            Sketch activeSketch = GetActiveSketch(model);
            Feature sketchFeature = GetSketchFeature(model, activeSketch);
            model.SketchManager.InsertSketch(UpdateEditRebuild: true);
            if (slotCount == 0 || sketchFeature == null)
            {
                Debug.WriteLine("[REPAIR HOLE] CreateRepairLooseCuts stopped. slotCount="
                    + slotCount + ", sketch=" + ((sketchFeature == null) ? "null" : SafeFeatureName(sketchFeature)));
                return null;
            }

            model.ClearSelection2(All: true);
            bool selected = sketchFeature.Select2(Append: false, 0);
            Debug.WriteLine("[REPAIR HOLE] select loose sketch before cut=" + selected);
            if (!selected)
            {
                return null;
            }

            Feature feature = TryCutBlind(model, depthM);
            if (feature != null)
            {
                feature.Name = "RH-Loose-Cut";
                ApplyRepairCutSheetThicknessLink(model, feature, depthM);
            }
            Debug.WriteLine("[REPAIR HOLE] loose cut feature="
                + ((feature == null) ? "null" : SafeFeatureName(feature))
                + ", slots=" + slotCount);
            return feature;
        }

        private bool ContainsNearPoint(List<double[]> points, double[] point, double tolerance)
        {
            if (points == null || !IsPoint(point))
            {
                return false;
            }
            foreach (double[] point2 in points)
            {
                if (IsPoint(point2) && Distance(point2, point) <= tolerance)
                {
                    return true;
                }
            }
            return false;
        }

        private Feature TryCreateRepairHoleWizardCuts(
            ModelDoc2 model,
            Face2 face,
            double[] wizardPickPoint,
            List<double[]> centers,
            List<double[]> directions,
            List<Feature> repairPointFeatures,
            LooseSize looseSize,
            double diameterM,
            double depthM,
            out int createdCount,
            out string message)
        {
            createdCount = 0;
            message = "";
            bool isLoose = looseSize != null;
            if (model == null || face == null || centers == null || centers.Count == 0
                || diameterM <= 1E-06 || (isLoose && looseSize.LengthM <= looseSize.WidthM))
            {
                message = "Thong so Hole Wizard khong hop le.";
                return null;
            }

            FacePlaneFrame planeFrame = CreateFacePlaneFrame(face);
            if (planeFrame == null)
            {
                message = "Khong tao duoc he toa do cua mat chon.";
                return null;
            }

            // Recorded SolidWorks macro values:
            // 2 = normal Hole Wizard hole, 8 = Hole Wizard straight slot.
            int genericHoleType = isLoose ? 8 : 2;
            Feature feature = TryCreateRepairHoleWizardSeed(
                model,
                face,
                wizardPickPoint,
                genericHoleType,
                diameterM,
                depthM,
                isLoose ? looseSize.LengthM : -1.0,
                out string seedMessage);
            if (feature == null)
            {
                message = seedMessage;
                return null;
            }

            Feature positionFeature = null;
            Sketch positionSketch = null;
            List<SketchPoint> createdPositionPoints = new List<SketchPoint>();
            bool sketchOpened = false;
            bool deleteFeatureAfterSketch = false;
            try
            {
                positionFeature = feature.GetFirstSubFeature() as Feature;
                if (positionFeature == null)
                {
                    message = "Hole Wizard khong co Position Sketch.";
                    TryDeleteRepairFeature(model, feature, includeAbsorbed: true);
                    return null;
                }

                model.ClearSelection2(All: true);
                if (!positionFeature.Select2(Append: false, 0))
                {
                    message = "Khong chon duoc Position Sketch cua Hole Wizard.";
                    TryDeleteRepairFeature(model, feature, includeAbsorbed: true);
                    return null;
                }
                model.EditSketch();
                sketchOpened = true;
                positionSketch = positionFeature.GetSpecificFeature2() as Sketch;
                if (positionSketch == null)
                {
                    message = "Khong doc duoc Position Sketch cua Hole Wizard.";
                    deleteFeatureAfterSketch = true;
                    return null;
                }

                int deletedPointCount = DeleteRepairHoleWizardDefaultPoints(model, positionSketch);
                int expectedPointCount = centers.Count;
                int createdPointCount = 0;
                int createdGuideLineCount = 0;

                for (int index = 0; index < centers.Count; index++)
                {
                    double[] centerModel = ProjectRepairPointToSketchPlane(planeFrame, centers[index]);
                    double[] centerSketch = ModelPointToSketchPoint(positionSketch, centerModel, log: false);
                    if (!IsPoint(centerSketch))
                    {
                        continue;
                    }

                    SketchPoint centerPoint;
                    bool previousAddToDb = model.SketchManager.AddToDB;
                    try
                    {
                        // Avoid automatic snapping/relations to a neighboring RH-P.
                        model.SketchManager.AddToDB = true;
                        centerPoint = model.SketchManager.CreatePoint(
                            centerSketch[0], centerSketch[1], 0.0);
                    }
                    finally
                    {
                        model.SketchManager.AddToDB = previousAddToDb;
                    }
                    if (centerPoint == null)
                    {
                        continue;
                    }
                    createdPointCount++;
                    createdPositionPoints.Add(centerPoint);

                    Feature pointFeature = (repairPointFeatures != null && index < repairPointFeatures.Count)
                        ? repairPointFeatures[index]
                        : null;
                    TryConstrainRepairSlotCenterToReferencePoint(
                        model,
                        centerPoint,
                        pointFeature,
                        index + 1);

                    if (isLoose)
                    {
                        // Fast FlatPattern path intentionally does not create RH-P for
                        // every hole.  CreatePoint leaves the new point selected; when
                        // pointFeature is null the old helper returned without clearing
                        // that selection, and SketchManager.CreateLine could then fail.
                        // Clear selection explicitly before creating the Slot guide line.
                        try
                        {
                            model.ClearSelection2(All: true);
                        }
                        catch
                        {
                        }
                        double[] slotDirection = (directions != null && index < directions.Count)
                            ? Normalize(directions[index])
                            : null;
                        if (slotDirection != null && IsPoint(planeFrame.Normal))
                        {
                            slotDirection = Normalize(Subtract(
                                slotDirection,
                                Scale(planeFrame.Normal, Dot(slotDirection, planeFrame.Normal))));
                        }
                        if (slotDirection == null)
                        {
                            slotDirection = Normalize(planeFrame.AxisU);
                        }
                        if (slotDirection == null)
                        {
                            Debug.WriteLine("[REPAIR HOLE] Loose HW direction unavailable. index=" + (index + 1));
                            continue;
                        }

                        double halfOverallLength = looseSize.LengthM / 2.0;
                        double[] startModel = ProjectRepairPointToSketchPlane(
                            planeFrame,
                            Add(centerModel, Scale(slotDirection, 0.0 - halfOverallLength)));
                        double[] endModel = ProjectRepairPointToSketchPlane(
                            planeFrame,
                            Add(centerModel, Scale(slotDirection, halfOverallLength)));
                        double[] startSketch = ModelPointToSketchPoint(positionSketch, startModel, log: false);
                        double[] endSketch = ModelPointToSketchPoint(positionSketch, endModel, log: false);

                        bool lineCreated = false;
                        if (IsPoint(startSketch) && IsPoint(endSketch))
                        {
                            SketchSegment dirLine = model.SketchManager.CreateLine(
                                startSketch[0], startSketch[1], 0.0,
                                endSketch[0], endSketch[1], 0.0);

                            if (dirLine != null)
                            {
                                dirLine.ConstructionGeometry = true;
                                lineCreated = true;
                                createdGuideLineCount++;
                            }
                        }

                        Debug.WriteLine("[REPAIR HOLE] Loose HW control line. index=" + (index + 1)
                        + ", centerMm=" + FormatRepairPoint(centerModel)
                        + ", widthMm=" + (looseSize.WidthM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                        + ", slotLengthMm=" + (looseSize.LengthM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                        + ", center=True"
                        + ", guideLine=" + lineCreated);
                    }
                }

                Debug.WriteLine("[REPAIR HOLE] Hole Wizard Position Sketch updated. type="
                    + (isLoose ? "Loose" : "Circle")
                    + ", deletedDefaultPoints=" + deletedPointCount
                    + ", createdPoints=" + createdPointCount + "/" + expectedPointCount);
                if (createdPointCount != expectedPointCount)
                {
                    message = "So point Position Sketch khong dung. Tao duoc "
                        + createdPointCount + "/" + expectedPointCount + ".";
                    deleteFeatureAfterSketch = true;
                    return null;
                }

                if (isLoose && createdGuideLineCount != expectedPointCount)
                {
                    message = "Slot guide line khong dung. Tao duoc "
                        + createdGuideLineCount + "/" + expectedPointCount + ".";
                    Debug.WriteLine(
                        "[REPAIR HOLE FAST SLOT] FAIL guideLine="
                        + createdGuideLineCount.ToString(CultureInfo.InvariantCulture)
                        + "/"
                        + expectedPointCount.ToString(CultureInfo.InvariantCulture));
                    deleteFeatureAfterSketch = true;
                    return null;
                }
            }
            catch (Exception ex)
            {
                message = "Cap nhat Position Sketch Hole Wizard that bai: " + ex.Message;
                Debug.WriteLine("[REPAIR HOLE] Hole Wizard position update failed: " + ex);
                deleteFeatureAfterSketch = true;
                return null;
            }
            finally
            {
                if (sketchOpened)
                {
                    TryExitActiveSketch(model);
                }
                model.ClearSelection2(All: true);
                if (deleteFeatureAfterSketch)
                {
                    TryDeleteRepairFeature(model, feature, includeAbsorbed: true);
                }
            }

            int expectedCount = centers.Count;
            if (!TryVerifyRepairHoleWizardFeature(
                model,
                feature,
                diameterM,
                0.0,
                isLoose ? looseSize.LengthM : -1.0,
                expectedCount,
                out string verifyMessage))
            {
                message = verifyMessage;
                Debug.WriteLine("[REPAIR HOLE] Hole Wizard verification failed: " + verifyMessage);
                TryDeleteRepairFeature(model, feature, includeAbsorbed: true);
                return null;
            }

            createdCount = centers.Count;
            if (!TryVerifyRepairPositionPoints(
                    positionSketch, createdPositionPoints, centers, planeFrame,
                    out string positionMessage))
            {
                message = positionMessage;
                Debug.WriteLine("[REPAIR HOLE] Position verification failed: " + message);
                TryDeleteRepairFeature(model, feature, includeAbsorbed: true);
                createdCount = 0;
                return null;
            }
            Debug.WriteLine("[REPAIR HOLE] " + positionMessage);
            feature.Name = isLoose
                ? "RH-HW-Loose-" + (looseSize.WidthM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                    + "x" + (looseSize.LengthM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                : "RH-HW-Circle-" + (diameterM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
            message = verifyMessage;
            Debug.WriteLine("[REPAIR HOLE] Hole Wizard verified. feature=" + SafeFeatureName(feature)
                + ", holes=" + createdCount + ", " + verifyMessage);
            return feature;
        }

        private bool TryVerifyRepairPositionPoints(
            Sketch sketch,
            IList<SketchPoint> points,
            IList<double[]> expectedCenters,
            FacePlaneFrame frame,
            out string message)
        {
            message = "";
            if (sketch == null || points == null || expectedCenters == null
                || points.Count != expectedCenters.Count)
            {
                message = "Không đủ điểm Position Sketch để kiểm tra tọa độ Repair.";
                return false;
            }
            const double positionToleranceM = 0.00001; // 0.01 mm
            double maximumErrorM = 0.0;
            try
            {
                for (int i = 0; i < points.Count; i++)
                {
                    SketchPoint point = points[i];
                    double[] actual = point == null ? null : SketchPointToModelPoint(
                        sketch, new double[] { point.X, point.Y, point.Z }, log: false);
                    double[] expected = ProjectRepairPointToSketchPlane(frame, expectedCenters[i]);
                    if (!IsPoint(actual) || !IsPoint(expected))
                    {
                        message = "Không đọc được tọa độ điểm Repair " + (i + 1) + ".";
                        return false;
                    }
                    double errorM = Distance(actual, expected);
                    maximumErrorM = Math.Max(maximumErrorM, errorM);
                    if (errorM > positionToleranceM)
                    {
                        message = "Điểm Repair " + (i + 1) + " bị bắt sai vị trí: lệch "
                            + (errorM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                            + " mm. Hãy Reset và quét lại mặt.";
                        return false;
                    }
                }
            }
            catch (Exception ex)
            {
                message = "Không kiểm tra được tọa độ điểm Repair: " + ex.Message;
                return false;
            }
            message = "Position verified: " + points.Count + "/" + expectedCenters.Count
                + ", maxErrorMm=" + (maximumErrorM * 1000.0).ToString("0.######", CultureInfo.InvariantCulture);
            return true;
        }

        private bool TrySelectRepairHoleWizardFaceAtPoint(
            ModelDoc2 model,
            Face2 face,
            double[] pickPoint,
            double diameterM)
        {
            if (model == null || face == null || !IsPoint(pickPoint))
            {
                return false;
            }
            try
            {
                double[] pointOnFace = GetClosestPointOnFace(face, pickPoint);
                if (!IsPoint(pointOnFace))
                {
                    return false;
                }
                double[] normal;
                if (!TryGetFaceNormalAtPoint(face, pointOnFace, out normal) || !IsPoint(normal))
                {
                    normal = CreateFacePlaneFrame(face)?.Normal;
                }
                normal = Normalize(normal);
                if (!IsPoint(normal))
                {
                    return false;
                }

                double startOffset = Math.Max(1E-05, diameterM * 0.02);
                double[] rayStart = Add(pointOnFace, Scale(normal, startOffset));
                double rayRadius = Math.Max(1E-05, diameterM * 0.10);
                bool selected = model.Extension.SelectByRay(
                    rayStart[0],
                    rayStart[1],
                    rayStart[2],
                    -normal[0],
                    -normal[1],
                    -normal[2],
                    rayRadius,
                    (int)swSelectType_e.swSelFACES,
                    false,
                    0,
                    0);
                Debug.WriteLine("[REPAIR HOLE] SelectByRay Hole Wizard face. result=" + selected
                    + ", pointMm=" + FormatRepairPoint(pointOnFace)
                    + ", normal=" + FormatRepairVector(normal)
                    + ", radiusMm=" + (rayRadius * 1000.0).ToString("0.###", CultureInfo.InvariantCulture));
                return selected;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE] SelectByRay Hole Wizard face failed: "
                    + ex.GetType().Name + " - " + ex.Message);
                return false;
            }
        }

        private Feature TryCreateRepairHoleWizardSeed(
            ModelDoc2 model,
            Face2 face,
            double[] wizardPickPoint,
            int genericHoleType,
            double diameterM,
            double depthM,
            double slotLengthM,
            out string message)
        {
            message = "";
            double diameterMm = diameterM * 1000.0;
            string compactDiameter = diameterMm.ToString("0.###", CultureInfo.InvariantCulture);
            double databaseSeedDiameterMm = GetRepairHoleWizardDatabaseSeedDiameter(diameterMm);
            string databaseDiameter = FormatRepairHoleWizardDatabaseDiameter(databaseSeedDiameterMm);
            List<string> sizeNames = new List<string>
        {
			// SSize must be an exact key from the Hole Wizard database. Integer
			// metric sizes are stored with one decimal place (for example Ø8.0),
			// even though the Task Pane displays the compact value "8".
			"Ø" + databaseDiameter,
            "⌀" + databaseDiameter,
            "φ" + databaseDiameter,
            "O" + databaseDiameter,
            databaseDiameter
        }.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            Debug.WriteLine("[REPAIR HOLE] Hole Wizard size sync. inputMm="
                + compactDiameter
                + ", databaseSeedMm=" + databaseDiameter
                + ", candidates=" + string.Join(" | ", sizeNames));

            foreach (string sizeName in sizeNames)
            {
                model.ClearSelection2(All: true);
                bool selectedDirect = SelectFace(face, append: false);
                bool selectedByRay = false;
                if (!selectedDirect)
                {
                    selectedByRay = TrySelectRepairHoleWizardFaceAtPoint(
                        model,
                        face,
                        wizardPickPoint,
                        diameterM);
                }
                if (!selectedDirect && !selectedByRay)
                {
                    message = "Khong chon duoc mat goc cho Hole Wizard.";
                    return null;
                }
                int selectionCount = 0;
                int selectionType = -1;
                try
                {
                    if (model.SelectionManager is SelectionMgr selectionManager)
                    {
                        selectionCount = selectionManager.GetSelectedObjectCount2(-1);
                        if (selectionCount > 0)
                        {
                            selectionType = selectionManager.GetSelectedObjectType3(1, -1);
                        }
                    }
                }
                catch
                {
                }
                Debug.WriteLine("[REPAIR HOLE] Hole Wizard face selection."
                    + " direct=" + selectedDirect
                    + ", rayFallback=" + selectedByRay
                    + ", count=" + selectionCount
                    + ", type=" + selectionType
                    + ", pickMm=" + FormatRepairPoint(wizardPickPoint));
                Feature feature = TryCallRepairHoleWizard5(
                    model,
                    genericHoleType,
                    sizeName,
                    diameterM,
                    depthM,
                    slotLengthM,
                    partAllBodies: false);
                Debug.WriteLine("[REPAIR HOLE] Hole Wizard seed (macro scope). type=" + genericHoleType
                    + ", size=" + sizeName
                    + ", result=" + ((feature == null) ? "null" : SafeFeatureName(feature)));
                if (feature != null)
                {
                    return feature;
                }

                // HoleWizard5 can consume the face selection even when it returns null.
                // Select the face again before retrying with Part-specific body scope.
                model.ClearSelection2(All: true);
                bool fallbackSelectedDirect = SelectFace(face, append: false);
                bool fallbackSelectedByRay = false;
                if (!fallbackSelectedDirect)
                {
                    fallbackSelectedByRay = TrySelectRepairHoleWizardFaceAtPoint(
                        model,
                        face,
                        wizardPickPoint,
                        diameterM);
                }
                if (!fallbackSelectedDirect && !fallbackSelectedByRay)
                {
                    message = "Khong chon lai duoc mat goc cho Hole Wizard (Part fallback).";
                    return null;
                }
                feature = TryCallRepairHoleWizard5(
                    model,
                    genericHoleType,
                    sizeName,
                    diameterM,
                    depthM,
                    slotLengthM,
                    partAllBodies: true);
                Debug.WriteLine("[REPAIR HOLE] Hole Wizard seed (Part all bodies). type=" + genericHoleType
                    + ", size=" + sizeName
                    + ", direct=" + fallbackSelectedDirect
                    + ", rayFallback=" + fallbackSelectedByRay
                    + ", result=" + ((feature == null) ? "null" : SafeFeatureName(feature)));
                if (feature != null)
                {
                    return feature;
                }
            }
            message = "HoleWizard5 tra ve null voi size: " + string.Join(", ", sizeNames);
            return null;
        }

        private double GetRepairHoleWizardDatabaseSeedDiameter(double requestedDiameterMm)
        {
            double[] knownAnsiMetricSizes =
            {
            3.3, 4.2, 5.2, 6.2, 6.5, 8.0, 10.0
        };
            foreach (double knownSize in knownAnsiMetricSizes)
            {
                if (Math.Abs(requestedDiameterMm - knownSize) <= 1E-06)
                {
                    return knownSize;
                }
            }

            // A custom diameter still needs a valid database SSize so that the
            // feature can be edited later. Diameter/Length are supplied separately
            // and remain the values requested by the user.
            return 4.2;
        }

        private string FormatRepairHoleWizardDatabaseDiameter(double diameterMm)
        {
            if (Math.Abs(diameterMm - Math.Round(diameterMm)) <= 1E-06)
            {
                return diameterMm.ToString("0.0", CultureInfo.InvariantCulture);
            }

            return diameterMm.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private Feature TryCallRepairHoleWizard5(
            ModelDoc2 model,
            int genericHoleType,
            string sizeName,
            double diameterM,
            double depthM,
            double slotLengthM,
            bool partAllBodies)
        {
            try
            {
                // Match the exact depth recorded by the working SolidWorks macro.
                // EndType 2 is Through Next; keep this input identical for diagnosis.
                const double macroDepthM = 0.002;
                Feature feature = null;

                if (genericHoleType == 8 && slotLengthM > 0)
                {
                    string diagnosticMsg;
                    using (var schemeOverride = SlotSchemeOverride.TrySetOverallScheme(swApp, out diagnosticMsg))
                    {
                        if (schemeOverride == null)
                        {
                            Debug.WriteLine("[REPAIR HOLE] " + diagnosticMsg);
                            return null;
                        }

                        Debug.WriteLine("[REPAIR HOLE] " + diagnosticMsg);

                        feature = model.FeatureManager.HoleWizard5(
                            genericHoleType,
                            1,
                            39,
                            sizeName,
                            2,
                            diameterM,
                            macroDepthM,
                            slotLengthM > 1E-06 ? slotLengthM : -1.0,
                            0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0,
                            -1.0, -1.0, -1.0, -1.0, -1.0,
                            "",
                            RevDir: false,
                            FeatureScope: !partAllBodies,
                            AutoSelect: !partAllBodies,
                            AssemblyFeatureScope: !partAllBodies,
                            AutoSelectComponents: !partAllBodies,
                            PropagateFeatureToParts: false);
                        if (feature != null && slotLengthM > diameterM + 1E-06)
                        {
                            string schemeApplyMsg;
                            SlotSchemeOverride.TryEnsureSlotFeatureOverallScheme(swApp, model, feature, out schemeApplyMsg);
                            Debug.WriteLine("[REPAIR HOLE] " + schemeApplyMsg);
                        }
                    }
                }
                else
                {
                    feature = model.FeatureManager.HoleWizard5(
                        genericHoleType,
                        1,
                        39,
                        sizeName,
                        2,
                        diameterM,
                        macroDepthM,
                        slotLengthM > 1E-06 ? slotLengthM : -1.0,
                        0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0,
                        -1.0, -1.0, -1.0, -1.0, -1.0,
                        "",
                        RevDir: false,
                        FeatureScope: !partAllBodies,
                        AutoSelect: !partAllBodies,
                        AssemblyFeatureScope: !partAllBodies,
                        AutoSelectComponents: !partAllBodies,
                        PropagateFeatureToParts: false);
                }
                int selectionCount = -1;
                try
                {
                    if (model.SelectionManager is SelectionMgr selectionManager)
                    {
                        selectionCount = selectionManager.GetSelectedObjectCount2(-1);
                    }
                }
                catch
                {
                }
                Debug.WriteLine("[REPAIR HOLE] HoleWizard5 attempt="
                    + (partAllBodies ? "part-all-bodies" : "macro-scope")
                    + ", inputMm=" + (diameterM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                    + ", slotLengthMm=" + ((slotLengthM > 1E-06)
                        ? (slotLengthM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                        : "<none>")
                    + ", sizeKey=" + sizeName
                    + ", selectionCount=" + selectionCount
                    + ", result=" + ((feature == null) ? "null" : SafeFeatureName(feature)));
                return feature;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE] HoleWizard5 call failed. attempt="
                    + (partAllBodies ? "part-all-bodies" : "macro-scope")
                    + ", type=" + genericHoleType
                    + ", size=" + sizeName
                    + ", diameterMm=" + (diameterM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                    + ", depthMm=2"
                    + ", error=" + ex.GetType().Name + " - " + ex.Message);
                return null;
            }
        }

        private int DeleteRepairHoleWizardDefaultPoints(ModelDoc2 model, Sketch sketch)
        {
            int deletedCount = 0;
            if (model == null || sketch == null)
            {
                return deletedCount;
            }
            List<SketchPoint> points = GetSketchPoints(sketch);
            foreach (SketchPoint point in points)
            {
                try
                {
                    model.ClearSelection2(All: true);
                    bool selected = SelectSketchPoint(point, append: false);
                    if (!selected && model.SelectionManager is SelectionMgr selectionManager)
                    {
                        selected = selectionManager.AddSelectionListObject(point, null);
                    }
                    if (selected)
                    {
                        model.EditDelete();
                        deletedCount++;
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("[REPAIR HOLE] delete default Hole Wizard point failed: " + ex.Message);
                }
            }
            model.ClearSelection2(All: true);
            return deletedCount;
        }

        private string FormatRepairPoint(double[] point)
        {
            if (!IsPoint(point))
            {
                return "<null>";
            }
            return "("
                + (point[0] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + ","
                + (point[1] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + ","
                + (point[2] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + ")";
        }

        private bool TryVerifyRepairHoleWizardFeature(
            ModelDoc2 model,
            Feature feature,
            double requestedDiameterM,
            double requestedDepthM,
            double requestedLengthM,
            int requestedCount,
            out string message)
        {
            message = "";
            if (model == null || feature == null)
            {
                message = "Khong co feature Hole Wizard de kiem tra.";
                return false;
            }

            IWizardHoleFeatureData2 data = null;
            bool accessed = false;
            try
            {
                data = feature.GetDefinition() as IWizardHoleFeatureData2;
                if (data == null)
                {
                    message = "Feature tao ra khong phai Hole Wizard.";
                    return false;
                }
                try
                {
                    accessed = data.AccessSelections(model, null);
                }
                catch
                {
                    accessed = false;
                }

                List<double> diameterValues = new List<double>();
                TryAddPositiveHoleWizardValue(diameterValues, () => data.Diameter);
                TryAddPositiveHoleWizardValue(diameterValues, () => data.HoleDiameter);
                TryAddPositiveHoleWizardValue(diameterValues, () => data.ThruHoleDiameter);
                double actualDiameterM = GetNearestValue(diameterValues, requestedDiameterM);
                if (double.IsNaN(actualDiameterM) || Math.Abs(actualDiameterM - requestedDiameterM) > 1E-05)
                {
                    message = "Sai duong kinh Hole Wizard. Yeu cau="
                        + (requestedDiameterM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                        + " mm, thuc te=" + FormatHoleWizardMillimeters(actualDiameterM) + " mm.";
                    return false;
                }

                double actualDepthM = double.NaN;
                if (requestedDepthM > 1E-06)
                {
                    List<double> depthValues = new List<double>();
                    TryAddPositiveHoleWizardValue(depthValues, () => data.Depth);
                    TryAddPositiveHoleWizardValue(depthValues, () => data.HoleDepth);
                    TryAddPositiveHoleWizardValue(depthValues, () => data.ThruHoleDepth);
                    actualDepthM = GetNearestValue(depthValues, requestedDepthM);
                    if (double.IsNaN(actualDepthM) || Math.Abs(actualDepthM - requestedDepthM) > 1E-05)
                    {
                        message = "Sai chieu sau Hole Wizard. Yeu cau="
                            + (requestedDepthM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                            + " mm, thuc te=" + FormatHoleWizardMillimeters(actualDepthM) + " mm.";
                        return false;
                    }
                }

                double actualLengthM = double.NaN;
                if (requestedLengthM > 1E-06)
                {
                    try
                    {
                        actualLengthM = data.Length;
                    }
                    catch
                    {
                        actualLengthM = double.NaN;
                    }
                    if (double.IsNaN(actualLengthM)
                        || Math.Abs(actualLengthM - requestedLengthM) > 1E-05)
                    {
                        message = "Sai Slot Length. Yeu cau="
                            + (requestedLengthM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                            + " mm, thuc te=" + FormatHoleWizardMillimeters(actualLengthM) + " mm.";
                        return false;
                    }
                }

                int actualCount = -1;
                try
                {
                    actualCount = data.GetSketchPointCount();
                }
                catch
                {
                    actualCount = -1;
                }
                if (actualCount >= 0 && actualCount != requestedCount)
                {
                    message = "Sai so diem Hole Wizard. Yeu cau=" + requestedCount + ", thuc te=" + actualCount + ".";
                    return false;
                }

                message = "Hole Wizard: D="
                    + (actualDiameterM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                    + " mm, "
                    + ((requestedDepthM > 1E-06)
                        ? "depth=" + (actualDepthM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + " mm"
                        : "end=Through Next")
                    + ((requestedLengthM > 1E-06)
                        ? ", slotLength=" + (actualLengthM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + " mm"
                        : "")
                    + ", points=" + ((actualCount >= 0) ? actualCount.ToString(CultureInfo.InvariantCulture) : requestedCount.ToString(CultureInfo.InvariantCulture)) + ".";
                return true;
            }
            catch (Exception ex)
            {
                message = "Khong doc lai duoc thong so Hole Wizard: " + ex.Message;
                return false;
            }
            finally
            {
                if (data != null && accessed)
                {
                    try
                    {
                        data.ReleaseSelectionAccess();
                    }
                    catch
                    {
                    }
                }
            }
        }

        private void TryAddPositiveHoleWizardValue(List<double> values, Func<double> getter)
        {
            if (values == null || getter == null)
            {
                return;
            }
            try
            {
                double value = getter();
                if (!double.IsNaN(value) && !double.IsInfinity(value) && value > 1E-09)
                {
                    values.Add(value);
                }
            }
            catch
            {
            }
        }

        private double GetNearestValue(List<double> values, double target)
        {
            if (values == null || values.Count == 0)
            {
                return double.NaN;
            }
            return values.OrderBy(value => Math.Abs(value - target)).First();
        }

        private string FormatHoleWizardMillimeters(double valueM)
        {
            return double.IsNaN(valueM)
                ? "khong doc duoc"
                : (valueM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
        }

        private void TryExitActiveSketch(ModelDoc2 model)
        {
            if (model == null || GetActiveSketch(model) == null)
            {
                return;
            }
            try
            {
                model.SketchManager.InsertSketch(UpdateEditRebuild: true);
            }
            catch
            {
            }
        }

        private void TryDeleteRepairFeature(ModelDoc2 model, Feature feature, bool includeAbsorbed)
        {
            if (model == null || feature == null)
            {
                return;
            }
            try
            {
                model.ClearSelection2(All: true);
                if (feature.Select2(Append: false, 0))
                {
                    int options = includeAbsorbed ? (int)swDeleteSelectionOptions_e.swDelete_Absorbed : 0;
                    if (!model.Extension.DeleteSelection2(options))
                    {
                        model.EditDelete();
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE] delete temporary/invalid feature failed: " + ex.Message);
            }
            finally
            {
                model.ClearSelection2(All: true);
            }
        }

        private Feature CreateRepairHoleCuts(ModelDoc2 model, Face2 face, List<double[]> centers, List<Feature> repairPointFeatures, double diameterM, double depthM, out int circleCount)
        {
            circleCount = 0;
            if (model == null || face == null || centers == null || centers.Count == 0 || diameterM <= 1E-06 || depthM <= 1E-06)
            {
                return null;
            }
            model.ClearSelection2(All: true);
            if (!SelectFace(face, append: false))
            {
                Debug.WriteLine("[REPAIR HOLE] CreateRepairHoleCuts cannot select face.");
                return null;
            }
            model.SketchManager.InsertSketch(UpdateEditRebuild: true);
            int num = 0;
            List<SketchSegment> list = new List<SketchSegment>();
            FacePlaneFrame planeFrame = CreateFacePlaneFrame(face);
            double[] safeBase = GetRepairSafeSketchCircleBase(face, planeFrame, centers);
            foreach (double[] center in centers)
            {
                num++;
                double[] target = ProjectRepairPointToSketchPlane(planeFrame, center);
                if (!IsPoint(target))
                {
                    Debug.WriteLine("[REPAIR HOLE] skip center " + num + ": cannot project to sketch plane.");
                    continue;
                }
                double[] safeCenter = GetRepairSafeSketchCircleCenter(planeFrame, safeBase, diameterM, num);
                SketchSegment sketchSegment = CreateRepairSketchCircle(model, planeFrame, safeCenter, diameterM);
                if (sketchSegment == null)
                {
                    sketchSegment = model.SketchManager.CreateCircleByRadius(target[0], target[1], target[2], diameterM / 2.0);
                }
                if (sketchSegment != null)
                {
                    circleCount++;
                    list.Add(sketchSegment);
                    Feature pointFeature = ((repairPointFeatures != null && num - 1 < repairPointFeatures.Count) ? repairPointFeatures[num - 1] : null);
                    TryConstrainRepairCircleToReferencePoint(model, sketchSegment, pointFeature, num);
                    continue;
                }
                Debug.WriteLine("[REPAIR HOLE] skip center " + num + ": CreateCircle failed at target (" + (target[0] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "," + (target[1] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "," + (target[2] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + ")");
            }
            Debug.WriteLine("[REPAIR HOLE] sketch circles created=" + circleCount + "/" + centers.Count);
            TryConstrainRepairHoleDiameters(model, list, diameterM);
            if (circleCount == 0)
            {
                model.SketchManager.InsertSketch(UpdateEditRebuild: true);
                return null;
            }
            Sketch activeSketch = GetActiveSketch(model);
            Feature sketchFeature = GetSketchFeature(model, activeSketch);
            Debug.WriteLine("[REPAIR HOLE] active sketch feature=" + ((sketchFeature == null) ? "null" : SafeFeatureName(sketchFeature)));
            model.SketchManager.InsertSketch(UpdateEditRebuild: true);
            model.ClearSelection2(All: true);
            Debug.WriteLine("[REPAIR HOLE] select sketch before cut=" + (sketchFeature?.Select2(Append: false, 0) ?? false));
            Feature feature = TryCutBlind(model, depthM);
            if (feature != null)
            {
                feature.Name = "RH-Cut";
                ApplyRepairCutSheetThicknessLink(model, feature, depthM);
            }
            Debug.WriteLine("[REPAIR HOLE] cut feature=" + ((feature == null) ? "null" : SafeFeatureName(feature)));
            return feature;
        }

        private double[] GetRepairSafeSketchCircleBase(Face2 face, FacePlaneFrame planeFrame, List<double[]> centers)
        {
            double[] center;
            if (face != null && planeFrame != null && TryGetFaceBoxCenter(face, planeFrame, out center) && IsPoint(center))
            {
                return planeFrame.ProjectToPlane(center);
            }
            if (centers != null)
            {
                foreach (double[] item in centers)
                {
                    if (IsPoint(item))
                    {
                        return ProjectRepairPointToSketchPlane(planeFrame, item);
                    }
                }
            }
            if (planeFrame != null && IsPoint(planeFrame.Origin))
            {
                return planeFrame.Origin;
            }
            return new double[3];
        }

        private double[] GetRepairSafeSketchCircleCenter(FacePlaneFrame planeFrame, double[] basePoint, double diameterM, int index)
        {
            if (!IsPoint(basePoint))
            {
                return null;
            }
            double spacing = Math.Max(diameterM * 2.5, 0.005);
            int column = Math.Max(0, index - 1) % 5;
            int row = Math.Max(0, index - 1) / 5;
            double[] axisU = (planeFrame != null && IsPoint(planeFrame.AxisU)) ? planeFrame.AxisU : new double[3] { 1.0, 0.0, 0.0 };
            double[] axisV = (planeFrame != null && IsPoint(planeFrame.AxisV)) ? planeFrame.AxisV : new double[3] { 0.0, 1.0, 0.0 };
            return Add(Add(basePoint, Scale(axisU, spacing * column)), Scale(axisV, spacing * row));
        }

        private SketchSegment CreateRepairSketchCircle(ModelDoc2 model, FacePlaneFrame planeFrame, double[] center, double diameterM)
        {
            if (model == null || !IsPoint(center) || diameterM <= 1E-06)
            {
                return null;
            }
            double radius = diameterM / 2.0;
            double[] axisU = (planeFrame != null && IsPoint(planeFrame.AxisU)) ? planeFrame.AxisU : new double[3] { 1.0, 0.0, 0.0 };
            double[] edge = Add(center, Scale(axisU, radius));
            try
            {
                SketchSegment sketchSegment = model.SketchManager.CreateCircle(center[0], center[1], center[2], edge[0], edge[1], edge[2]) as SketchSegment;
                if (sketchSegment != null)
                {
                    return sketchSegment;
                }
            }
            catch
            {
            }
            try
            {
                return model.SketchManager.CreateCircleByRadius(center[0], center[1], center[2], radius);
            }
            catch
            {
                return null;
            }
        }

        private Feature CreateRepairHoleCut(ModelDoc2 model, Face2 face, double[] center, double diameterM, double depthM)
        {
            if (model == null || face == null || !IsPoint(center) || diameterM <= 1E-06 || depthM <= 1E-06)
            {
                return null;
            }
            center = ProjectRepairPointToSketchPlane(CreateFacePlaneFrame(face), center);
            if (!IsPoint(center))
            {
                return null;
            }
            model.ClearSelection2(All: true);
            if (!SelectFace(face, append: false))
            {
                return null;
            }
            model.SketchManager.InsertSketch(UpdateEditRebuild: true);
            SketchSegment sketchSegment = model.SketchManager.CreateCircleByRadius(center[0], center[1], center[2], diameterM / 2.0);
            if (sketchSegment == null)
            {
                model.SketchManager.InsertSketch(UpdateEditRebuild: true);
                return null;
            }
            TryCreateRepairHoleDiameterDimension(model, sketchSegment, center, diameterM);
            model.SketchManager.InsertSketch(UpdateEditRebuild: true);
            Feature feature = TryCutBlind(model, depthM);
            if (feature != null)
            {
                feature.Name = "RH-Cut";
                ApplyRepairCutSheetThicknessLink(model, feature, depthM);
            }
            return feature;
        }

        private double[] ProjectRepairPointToSketchPlane(FacePlaneFrame planeFrame, double[] point)
        {
            if (!IsPoint(point))
            {
                return point;
            }
            if (planeFrame == null)
            {
                return point;
            }
            return planeFrame.ProjectToPlane(point);
        }

        private void TryConstrainRepairCircleToReferencePoint(ModelDoc2 model, SketchSegment circle, Feature pointFeature, int index)
        {
            if (model == null || circle == null || pointFeature == null)
            {
                Debug.WriteLine("[REPAIR HOLE] coincident skipped. index=" + index + ", hasPointFeature=" + (pointFeature != null));
                return;
            }
            SketchPoint repairCircleCenterPoint = GetRepairCircleCenterPoint(circle);
            if (repairCircleCenterPoint == null)
            {
                Debug.WriteLine("[REPAIR HOLE] coincident skipped: no circle center. index=" + index);
                return;
            }
            try
            {
                model.ClearSelection2(All: true);
                bool flag = SelectSketchPoint(repairCircleCenterPoint, append: false);
                bool flag2 = TrySelectReferencePointFeature(pointFeature, append: true);
                Debug.WriteLine("[REPAIR HOLE] coincident select. index=" + index + ", center=" + flag + ", point=" + flag2);
                if (flag && flag2)
                {
                    model.SketchAddConstraints("sgCOINCIDENT");
                    Debug.WriteLine("[REPAIR HOLE] coincident added. index=" + index + ", point=" + SafeFeatureName(pointFeature));
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE] coincident failed. index=" + index + ", " + ex.GetType().Name + " - " + ex.Message);
            }
            finally
            {
                model.ClearSelection2(All: true);
            }
        }

        private void TryConstrainRepairSlotCenterToReferencePoint(
            ModelDoc2 model,
            SketchPoint slotCenterPoint,
            Feature pointFeature,
            int index)
        {
            if (model == null || slotCenterPoint == null || pointFeature == null)
            {
                Debug.WriteLine("[REPAIR HOLE] loose center coincident skipped. index=" + index
                    + ", hasCenter=" + (slotCenterPoint != null)
                    + ", hasPointFeature=" + (pointFeature != null));

                // Important for the fast path: CreatePoint selects the point.
                // If there is no RH-P reference feature, clear that selection before
                // the caller creates the Slot construction/guide line.
                if (model != null)
                {
                    try
                    {
                        model.ClearSelection2(All: true);
                    }
                    catch
                    {
                    }
                }
                return;
            }
            try
            {
                model.ClearSelection2(All: true);
                bool centerSelected = SelectSketchPoint(slotCenterPoint, append: false);
                bool pointSelected = TrySelectReferencePointFeature(pointFeature, append: true);
                Debug.WriteLine("[REPAIR HOLE] loose center coincident select. index=" + index
                    + ", center=" + centerSelected
                    + ", point=" + pointSelected);
                if (centerSelected && pointSelected)
                {
                    model.SketchAddConstraints("sgCOINCIDENT");
                    Debug.WriteLine("[REPAIR HOLE] loose center coincident added. index=" + index
                        + ", point=" + SafeFeatureName(pointFeature));
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE] loose center coincident failed. index=" + index
                    + ", " + ex.GetType().Name + " - " + ex.Message);
            }
            finally
            {
                model.ClearSelection2(All: true);
            }
        }

        private bool TrySelectReferencePointFeature(Feature pointFeature, bool append)
        {
            if (pointFeature == null)
            {
                return false;
            }
            try
            {
                if (pointFeature.Select2(append, 0))
                {
                    return true;
                }
            }
            catch
            {
            }
            try
            {
                object specificFeature = pointFeature.GetSpecificFeature2();
                if (specificFeature != null)
                {
                    if (specificFeature is Entity entity && entity.Select4(append, null))
                    {
                        return true;
                    }
                }
            }
            catch
            {
            }
            try
            {
                if (swApp?.ActiveDoc is ModelDoc2 modelDoc)
                {
                    return modelDoc.Extension.SelectByID2(SafeFeatureName(pointFeature), "DATUMPOINT", 0.0, 0.0, 0.0, append, 0, null, 0);
                }
            }
            catch
            {
                return false;
            }
            return false;
        }

        private void TryConstrainRepairHoleDiameters(ModelDoc2 model, List<SketchSegment> circles, double diameterM)
        {
            if (model == null || circles == null || circles.Count == 0)
            {
                return;
            }
            try
            {
                if (circles.Count > 1)
                {
                    model.ClearSelection2(All: true);
                    bool flag = false;
                    foreach (SketchSegment circle in circles)
                    {
                        if (SelectSketchSegment(circle, flag))
                        {
                            flag = true;
                        }
                    }
                    if (flag)
                    {
                        model.SketchAddConstraints("sgSAMELENGTH");
                        Debug.WriteLine("[REPAIR HOLE] equal diameter relation added. circles=" + circles.Count);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE] equal diameter relation failed: " + ex.Message);
            }
            finally
            {
                model.ClearSelection2(All: true);
            }
            TryCreateRepairHoleDiameterDimension(model, circles[0], GetRepairCircleCenter(circles[0]), diameterM);
        }

        private SketchPoint GetRepairCircleCenterPoint(SketchSegment circle)
        {
            if (circle == null)
            {
                return null;
            }
            try
            {
                if (circle is SketchArc sketchArc && sketchArc.GetCenterPoint2() is SketchPoint result)
                {
                    return result;
                }
            }
            catch
            {
            }
            return null;
        }

        private double[] GetRepairCircleCenter(SketchSegment circle)
        {
            SketchPoint repairCircleCenterPoint = GetRepairCircleCenterPoint(circle);
            if (repairCircleCenterPoint == null)
            {
                return null;
            }
            return new double[3] { repairCircleCenterPoint.X, repairCircleCenterPoint.Y, repairCircleCenterPoint.Z };
        }

        private void ApplyRepairCutSheetThicknessLink(ModelDoc2 model, Feature feature, double depthM)
        {
            if (model == null || feature == null)
            {
                return;
            }
            IExtrudeFeatureData2 extrudeFeatureData = null;
            bool flag = false;
            try
            {
                extrudeFeatureData = feature.GetDefinition() as IExtrudeFeatureData2;
                if (extrudeFeatureData == null)
                {
                    Debug.WriteLine("[REPAIR HOLE] LinkToThickness skipped: feature data is not IExtrudeFeatureData2.");
                    return;
                }
                flag = extrudeFeatureData.AccessSelections(model, null);
                Debug.WriteLine("[REPAIR HOLE] LinkToThickness access=" + flag);
                extrudeFeatureData.NormalCut = true;
                extrudeFeatureData.LinkToThickness = true;
                if (depthM > 1E-06)
                {
                    extrudeFeatureData.SetDepth(Forward: true, depthM);
                }
                bool flag2 = feature.ModifyDefinition(extrudeFeatureData, model, null);
                Debug.WriteLine("[REPAIR HOLE] LinkToThickness modified=" + flag2 + ", normalCut=" + extrudeFeatureData.NormalCut + ", linkToThickness=" + extrudeFeatureData.LinkToThickness);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE] LinkToThickness failed: " + ex.GetType().Name + " - " + ex.Message);
            }
            finally
            {
                if (extrudeFeatureData != null && flag)
                {
                    try
                    {
                        extrudeFeatureData.ReleaseSelectionAccess();
                    }
                    catch
                    {
                    }
                }
            }
        }

        private void TryCreateRepairHoleDiameterDimension(ModelDoc2 model, SketchSegment circle, double[] center, double diameterM)
        {
            if (model == null || circle == null || !IsPoint(center))
            {
                return;
            }
            try
            {
                model.ClearSelection2(All: true);
                bool flag = false;
                try
                {
                    flag = circle.Select4(Append: false, null);
                }
                catch
                {
                    flag = false;
                }
                if (flag)
                {
                    bool previousValue;
                    bool shouldRestore = TrySetInputDimensionOnCreate(model, enabled: false, out previousValue);
                    object obj2 = null;
                    try
                    {
                        obj2 = model.AddDimension2(
                            center[0] + diameterM * 0.65,
                            center[1] + diameterM * 0.35,
                            center[2]);
                    }
                    finally
                    {
                        RestoreInputDimensionOnCreate(model, shouldRestore, previousValue);
                    }
                    DisplayDimension displayDimension = obj2 as DisplayDimension;
                    Dimension dimension = null;
                    if (displayDimension != null)
                    {
                        dimension = displayDimension.GetDimension2(0);
                    }
                    if (dimension != null)
                    {
                        TrySetDimensionSystemValue(dimension, diameterM, "Repair Hole diameter");
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE] create diameter dimension failed: " + ex.Message);
            }
            finally
            {
                model.ClearSelection2(All: true);
            }
        }

        private bool TryParseLooseSize(string text, out LooseSize size)
        {
            size = null;
            text = (text ?? "").Trim().ToLowerInvariant().Replace("mm", "")
                .Replace(" ", "")
                .Replace("*", "x")
                .Replace("x", "x");
            string[] array = text.Split(new char[1] { 'x' }, StringSplitOptions.RemoveEmptyEntries);
            if (array.Length != 2)
            {
                return false;
            }
            if (!double.TryParse(array[0].Replace(",", "."), NumberStyles.Float, CultureInfo.InvariantCulture, out var result) || !double.TryParse(array[1].Replace(",", "."), NumberStyles.Float, CultureInfo.InvariantCulture, out var result2) || result <= 0.0 || result2 <= 0.0)
            {
                return false;
            }
            double num = Math.Min(result, result2);
            double num2 = Math.Max(result, result2);
            if (num2 <= num)
            {
                return false;
            }
            size = new LooseSize
            {
                WidthM = num / 1000.0,
                LengthM = num2 / 1000.0
            };
            return true;
        }

        private bool CreateLooseSlot(
            ModelDoc2 model,
            HolePoint point,
            double[] edgeDirection,
            double[] faceNormal,
            LooseSize size,
            out SketchPoint centerPoint)
        {
            centerPoint = null;
            if (model == null || point == null || size == null)
            {
                return false;
            }
            double num = size.WidthM / 2.0;
            double num2 = (size.LengthM - size.WidthM) / 2.0;
            double[] left = new double[3] { point.X, point.Y, point.Z };
            double[] array = Normalize(edgeDirection);
            double[] array2 = Normalize(Cross(faceNormal, array));
            if (array == null || array2 == null)
            {
                Debug.WriteLine("[REPAIR HOLE] CreateLooseSlot invalid direction/normal.");
                return false;
            }

            double[] array3 = Add(left, Scale(array, 0.0 - num2));
            double[] array4 = Add(left, Scale(array, num2));
            double[] array5 = Add(array3, Scale(array2, num));
            double[] array6 = Add(array4, Scale(array2, num));
            double[] array7 = Add(array3, Scale(array2, 0.0 - num));
            double[] array8 = Add(array4, Scale(array2, 0.0 - num));

            try
            {
                SketchSlot nativeSlot = model.SketchManager.CreateSketchSlot(
                    (int)swSketchSlotCreationType_e.swSketchSlotCreationType_line,
                    (int)swSketchSlotLengthType_e.swSketchSlotLengthType_CenterCenter,
                    size.WidthM,
                    array3[0], array3[1], array3[2],
                    array4[0], array4[1], array4[2],
                    array6[0], array6[1], array6[2],
                    1,
                    false);
                Debug.WriteLine("[REPAIR HOLE] CreateSketchSlot native result="
                    + ((nativeSlot == null) ? "null" : "ok")
                    + ", centerLengthMm=" + ((num2 * 2.0) * 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
                    + ", widthMm=" + (size.WidthM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture));
                if (nativeSlot != null)
                {
                    try
                    {
                        centerPoint = nativeSlot.GetCenterPointHandle();
                    }
                    catch (Exception ex2)
                    {
                        Debug.WriteLine("[REPAIR HOLE] GetCenterPointHandle failed: "
                            + ex2.GetType().Name + " - " + ex2.Message);
                    }
                    return true;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[REPAIR HOLE] CreateSketchSlot native failed: "
                    + ex.GetType().Name + " - " + ex.Message);
            }

            try
            {
                SketchSegment line1 = model.SketchManager.CreateLine(
                    array5[0], array5[1], array5[2],
                    array6[0], array6[1], array6[2]);
                SketchSegment arc1 = model.SketchManager.CreateArc(
                    array4[0], array4[1], array4[2],
                    array6[0], array6[1], array6[2],
                    array8[0], array8[1], array8[2],
                    -1);
                SketchSegment line2 = model.SketchManager.CreateLine(
                    array8[0], array8[1], array8[2],
                    array7[0], array7[1], array7[2]);
                SketchSegment arc2 = model.SketchManager.CreateArc(
                    array3[0], array3[1], array3[2],
                    array7[0], array7[1], array7[2],
                    array5[0], array5[1], array5[2],
                    -1);
                bool fallbackCreated = line1 != null && arc1 != null && line2 != null && arc2 != null;
                Debug.WriteLine("[REPAIR HOLE] manual loose fallback result=" + fallbackCreated);
                return fallbackCreated;
            }
            catch (Exception ex3)
            {
                Debug.WriteLine("[REPAIR HOLE] manual loose fallback failed: "
                    + ex3.GetType().Name + " - " + ex3.Message);
                return false;
            }
        }

        private bool SelectFace(Face2 face, bool append)
        {
            if (face == null)
            {
                return false;
            }
            if (face is Entity entity)
            {
                return entity.Select4(append, null);
            }
            return false;
        }

        private Feature TryCutBlind(ModelDoc2 model, double depthM)
        {
            if (model == null || depthM <= 1E-06)
            {
                return null;
            }
            FeatureManager featureManager = model.FeatureManager;
            bool[] array = new bool[2] { false, true };
            bool[] array2 = array;
            for (int i = 0; i < array2.Length; i++)
            {
                bool flag = array2[i];
                try
                {
                    Feature feature = featureManager.FeatureCut4(true, false, flag, 0, 0, depthM, depthM, false, false, false, false, 0.0, 0.0, false, false, false, false, true, true, true, true, true, false, 0, 0, false, false) as Feature;
                    Debug.WriteLine("[REPAIR HOLE] FeatureCut4 blind macro depthMm=" + (depthM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + ", reverse=" + flag + ", result=" + ((feature == null) ? "null" : SafeFeatureName(feature)));
                    if (feature != null)
                    {
                        return feature;
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("[REPAIR HOLE] FeatureCut4 blind macro failed. reverse=" + flag + ": " + ex.GetType().Name + " - " + ex.Message);
                }
            }
            bool[] array3 = array;
            for (int j = 0; j < array3.Length; j++)
            {
                bool flag2 = array3[j];
                try
                {
                    Feature feature2 = featureManager.FeatureCut3(true, false, flag2, 0, 0, depthM, depthM, false, false, false, false, 0.0, 0.0, false, false, false, false, true, true, true, false, false, false, 0, 0.0, false) as Feature;
                    Debug.WriteLine("[REPAIR HOLE] FeatureCut3 blind depthMm=" + (depthM * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + ", reverse=" + flag2 + ", result=" + ((feature2 == null) ? "null" : SafeFeatureName(feature2)));
                    if (feature2 != null)
                    {
                        return feature2;
                    }
                }
                catch (Exception ex2)
                {
                    Debug.WriteLine("[REPAIR HOLE] FeatureCut3 blind failed. reverse=" + flag2 + ": " + ex2.GetType().Name + " - " + ex2.Message);
                }
            }
            return null;
        }

        private Feature TryCutThroughAll(ModelDoc2 model)
        {
            if (model == null)
            {
                return null;
            }
            FeatureManager featureManager = model.FeatureManager;
            if (featureManager == null)
            {
                return null;
            }
            try
            {
                Feature feature = featureManager.FeatureCut4(true, false, false, 0, 1, 0.003, 0.01, false, false, false, false, 0.0174532925199433, 0.0174532925199433, false, false, false, false, true, true, true, true, true, false, 0, 0.0, false, false) as Feature;
                Debug.WriteLine("[MAKE HOLE] FeatureCut4 macro signature result=" + ((feature == null) ? "null" : SafeFeatureName(feature)));
                if (feature != null)
                {
                    return feature;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] FeatureCut4 macro signature failed: " + ex.GetType().Name + " - " + ex.Message);
            }
            try
            {
                Feature feature3 = featureManager.FeatureCut3(true, false, false, 1, 1, 0.01, 0.01, false, false, false, false, 0.0, 0.0, false, false, false, false, true, true, true, false, false, false, 0, 0.0, false) as Feature;
                Debug.WriteLine("[MAKE HOLE] FeatureCut3 signature result=" + ((feature3 == null) ? "null" : SafeFeatureName(feature3)));
                return feature3;
            }
            catch (Exception ex3)
            {
                Debug.WriteLine("[MAKE HOLE] FeatureCut3 signature failed: " + ex3.GetType().Name + " - " + ex3.Message);
            }
            return null;
        }


        private EdgeGeometry GetOffsetPathDirectionGeometry(List<double[]> pathPoints, EdgeGeometry fallback)
        {
            if (pathPoints == null || pathPoints.Count < 2)
            {
                return fallback;
            }
            double[] start = pathPoints.FirstOrDefault(IsPoint);
            double[] end = null;
            for (int i = pathPoints.Count - 1; i >= 0; i--)
            {
                if (IsPoint(pathPoints[i]))
                {
                    end = pathPoints[i];
                    break;
                }
            }
            if (!IsPoint(start) || !IsPoint(end))
            {
                return fallback;
            }
            double length = Distance(start, end);
            double[] direction = Normalize(Subtract(end, start));
            if (length <= 1E-06 || direction == null)
            {
                return fallback;
            }
            return new EdgeGeometry
            {
                Curve = fallback?.Curve,
                StartParam = fallback?.StartParam ?? 0.0,
                EndParam = fallback?.EndParam ?? 0.0,
                Start = start,
                End = end,
                Mid = Scale(Add(start, end), 0.5),
                Direction = direction,
                Length = length
            };
        }

        private void AddPatternDirectionPointsToActiveSketch(ModelDoc2 model, List<double[]> pathPoints)
        {
            if (model == null || pathPoints == null || pathPoints.Count < 2)
            {
                return;
            }
            double[] start = pathPoints.FirstOrDefault(IsPoint);
            double[] end = null;
            for (int i = pathPoints.Count - 1; i >= 0; i--)
            {
                if (IsPoint(pathPoints[i]))
                {
                    end = pathPoints[i];
                    break;
                }
            }
            if (!IsPoint(start) || !IsPoint(end))
            {
                return;
            }
            double[] direction = Normalize(Subtract(end, start));
            double length = Distance(start, end);
            if (direction == null || length <= 1E-06)
            {
                return;
            }
            double markerInset = Math.Min(Math.Max(length * 0.04, 0.001), 0.004);
            double[] startPoint = Add(start, Scale(direction, markerInset));
            double[] endPoint = Add(end, Scale(direction, 0.0 - markerInset));
            try
            {
                TryDeleteFeatureByName(model, "MH-DIR");
                SketchPoint startSketchPoint = model.SketchManager.CreatePoint(startPoint[0], startPoint[1], startPoint[2]);
                SketchPoint endSketchPoint = model.SketchManager.CreatePoint(endPoint[0], endPoint[1], endPoint[2]);
                Debug.WriteLine("[MAKE HOLE] Pattern direction points added to offset sketch. start=" + (startSketchPoint != null) + ", end=" + (endSketchPoint != null));
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Pattern direction points add failed: " + ex.Message);
            }
        }
        private void TryCreatePatternDirectionPreview(ModelDoc2 model, Face2 face, EdgeGeometry edgeGeometry)
        {
            if (model == null || edgeGeometry == null || !IsPoint(edgeGeometry.Start) || !IsPoint(edgeGeometry.End))
            {
                return;
            }
            double[] direction = Normalize(Subtract(edgeGeometry.End, edgeGeometry.Start));
            if (direction == null)
            {
                return;
            }
            Debug.WriteLine("[MAKE HOLE] Pattern direction point Start->End. start=(" + (edgeGeometry.Start[0] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "," + (edgeGeometry.Start[1] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "," + (edgeGeometry.Start[2] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "), end=(" + (edgeGeometry.End[0] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "," + (edgeGeometry.End[1] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "," + (edgeGeometry.End[2] * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + ")");
            try
            {
                TryDeleteFeatureByName(model, "MH-DIR");
                double markerInset = Math.Min(Math.Max(edgeGeometry.Length * 0.04, 0.001), 0.004);
                double[] startPoint = Add(edgeGeometry.Start, Scale(direction, markerInset));
                double[] endPoint = Add(edgeGeometry.End, Scale(direction, 0.0 - markerInset));
                model.ClearSelection2(All: true);
                model.SketchManager.Insert3DSketch(UpdateEditRebuild: true);
                Sketch activeSketch = GetActiveSketch(model);
                SketchPoint startSketchPoint = model.SketchManager.CreatePoint(startPoint[0], startPoint[1], startPoint[2]);
                SketchPoint endSketchPoint = model.SketchManager.CreatePoint(endPoint[0], endPoint[1], endPoint[2]);
                Feature sketchFeature = GetSketchFeature(model, activeSketch);
                if (sketchFeature != null)
                {
                    sketchFeature.Name = "MH-DIR";
                }
                model.SketchManager.Insert3DSketch(UpdateEditRebuild: true);
                model.ClearSelection2(All: true);
                Debug.WriteLine("[MAKE HOLE] Pattern direction points created start=" + (startSketchPoint != null) + ", end=" + (endSketchPoint != null) + ", feature=" + ((sketchFeature == null) ? "null" : SafeFeatureName(sketchFeature)));
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Pattern direction point failed: " + ex.Message);
                try
                {
                    model.SketchManager.Insert3DSketch(UpdateEditRebuild: true);
                }
                catch
                {
                }
            }
        }
        private void TryDeleteFeatureByName(ModelDoc2 model, string featureName)
        {
            if (model == null || string.IsNullOrWhiteSpace(featureName))
            {
                return;
            }
            Feature feature = FindFeatureByName(model, featureName);
            if (feature == null)
            {
                return;
            }
            try
            {
                model.ClearSelection2(All: true);
                if (feature.Select2(Append: false, 0))
                {
                    model.EditDelete();
                }
                model.ClearSelection2(All: true);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[MAKE HOLE] Delete feature by name failed. name=" + featureName + ", error=" + ex.Message);
            }
        }
        private bool IsPoint(double[] point)
        {
            return point != null && point.Length >= 3;
        }

        private double[] Add(double[] left, double[] right)
        {
            return new double[3]
            {
            left[0] + right[0],
            left[1] + right[1],
            left[2] + right[2]
            };
        }

        private double[] Subtract(double[] left, double[] right)
        {
            return new double[3]
            {
            left[0] - right[0],
            left[1] - right[1],
            left[2] - right[2]
            };
        }

        private double[] Scale(double[] vector, double scale)
        {
            return new double[3]
            {
            vector[0] * scale,
            vector[1] * scale,
            vector[2] * scale
            };
        }

        private double Dot(double[] left, double[] right)
        {
            return left[0] * right[0] + left[1] * right[1] + left[2] * right[2];
        }

        private double[] Cross(double[] left, double[] right)
        {
            return new double[3]
            {
            left[1] * right[2] - left[2] * right[1],
            left[2] * right[0] - left[0] * right[2],
            left[0] * right[1] - left[1] * right[0]
            };
        }

        private double Distance(double[] left, double[] right)
        {
            return Length(Subtract(left, right));
        }

        private double Length(double[] vector)
        {
            return Math.Sqrt(Dot(vector, vector));
        }

        private double[] Normalize(double[] vector)
        {
            double num = Length(vector);
            if (num <= 1E-07)
            {
                return null;
            }
            return Scale(vector, 1.0 / num);
        }
    }
}











