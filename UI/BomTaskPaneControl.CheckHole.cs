using System;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using ADDIN.Commands;
using ADDIN.UI;
using SolidWorks.Interop.sldworks;

namespace ADDIN
{
    public partial class BomTaskPaneControl
    {
        private Control checkHoleModeChoice;
        private Control checkHoleReportBeforeChoice;
        private CheckStudResultsView studResults;
        private ModelDoc2 studResultsModel;

        private void btnCheckAssemblyHole_Click(object sender, EventArgs e)
        {
            if (!CanRunModelMacro(btnCheckAssemblyHole)) return;
            if (checkHoleModeChoice == null)
            {
                checkHoleReportBeforeChoice = checkHoleResultsView;
                checkHoleModeChoice = CreateCheckHoleModeChoice(
                    () => RunAddinCommand("Check Hole", () => SelectCheckHoleMode(false)),
                    () => RunAddinCommand("Kiểm tra スタッド", () => SelectCheckHoleMode(true)));
            }
            ShowCheckHoleResultsView(checkHoleModeChoice);
        }

        private static Control CreateCheckHoleModeChoice(Action checkHoles, Action checkStuds)
        {
            var panel = new Panel { BackColor = TaiTheme.Surface, ForeColor = TaiTheme.Text };
            var options = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 3,
                Padding = new Padding(4, 4, 4, 0)
            };
            options.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            for (int row = 0; row < options.RowCount; row++) options.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            options.Controls.Add(new Label { Text = "Chọn kiểu kiểm tra", AutoSize = true,
                Font = TaiTheme.SmallStrong, Margin = new Padding(0, 0, 0, 8) }, 0, 0);
            AddOption("Kiểm tra lỗ và điểm cần xem", checkHoles, 1);
            AddOption("Kiểm tra スタッド", checkStuds, 2);
            panel.Controls.Add(options);
            return panel;

            void AddOption(string label, Action run, int row)
            {
                var button = new Button
                {
                    Text = label,
                    Font = TaiTheme.SmallStrong,
                    FlatStyle = FlatStyle.Flat,
                    BackColor = TaiTheme.AccentSoft,
                    ForeColor = TaiTheme.Accent,
                    UseVisualStyleBackColor = false,
                    TextAlign = ContentAlignment.MiddleLeft,
                    Dock = DockStyle.Fill,
                    AutoSize = true,
                    Padding = new Padding(8, 5, 8, 5),
                    Margin = new Padding(0, 0, 0, 6)
                };
                button.FlatAppearance.BorderColor = TaiTheme.AccentBorder;
                button.FlatAppearance.MouseOverBackColor = TaiTheme.AccentSoftHover;
                button.Click += (s, e) => run();
                options.Controls.Add(button, 0, row);
            }
        }

        private void SelectCheckHoleMode(bool stud)
        {
            if (!CanRunModelMacro(btnCheckAssemblyHole)) return;
            var previous = checkHoleReportBeforeChoice;
            CloseCheckHoleModeChoice();
            if (stud) RunStudInspection();
            else
            {
                ClearStudInspectionSketch();
                if (previous is CheckHoleResultsForm && !previous.IsDisposed) ShowCheckHoleResultsView(previous);
                RunCheckAssemblyHole();
            }
        }

        private void StartStudInspection()
        {
            RunAddinCommand("Kiểm tra スタッド", RunStudInspection);
        }

        private void RunStudInspection()
        {
            if (!CanRunModelMacro(btnCheckAssemblyHole)) return;
            var model = swApp.ActiveDoc as ModelDoc2;
            if (!(model is AssemblyDoc assembly)) return;

            assemblyHoleChecker?.CloseResults();
            assemblyHoleChecker = null;
            if (studResults == null || studResults.IsDisposed) studResults = new CheckStudResultsView(StartStudInspection);
            var resultView = studResults;
            ShowCheckHoleResultsView(resultView);
            resultView.BeginScan();
            bool? previousBusy = null;
            try
            {
                string editModeNotice = GetStudEditModeNotice(model);
                if (editModeNotice != null)
                {
                    resultView.Block(editModeNotice);
                    return;
                }
                previousBusy = swApp.CommandInProgress;
                swApp.CommandInProgress = true;
                var interval = Stopwatch.StartNew();
                var report = new CheckStudInterference(swApp).Scan(assembly, () =>
                {
                    if (interval.ElapsedMilliseconds < 125) return;
                    interval.Restart();
                    Application.DoEvents();
                    if (solidWorksClosing || resultView.IsDisposed || resultView.CancelRequested || !Equals(swApp.ActiveDoc, model))
                        throw new OperationCanceledException();
                });
                if (resultView.IsDisposed || solidWorksClosing || resultView.CancelRequested || !Equals(swApp.ActiveDoc, model))
                    throw new OperationCanceledException();
                string sketchNotice = null;
                try
                {
                    if (report.Issues.Any(issue => issue.SlotCenter != null) || !model.IsOpenedReadOnly())
                        new CheckAssemblyHole(swApp).ReplaceStudSketch(model, report.Issues);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("[CHECK STUD] Không vẽ được sketch: " + ex);
                    sketchNotice = "Chưa vẽ được line đỏ. " + ex.Message;
                }
                studResultsModel = model;
                int stamp = model.GetUpdateStamp();
                resultView.SetResult(report, issue => RunAddinCommand("Xem vị trí スタッド", () =>
                {
                    try
                    {
                        if (!Equals(swApp.ActiveDoc, model) || model.GetUpdateStamp() != stamp)
                        {
                            resultView.SetNotice("Assembly đã thay đổi. Hãy kiểm tra lại.");
                            return;
                        }
                        var view = model.ActiveView as ModelView;
                        var math = swApp.GetMathUtility() as MathUtility;
                        var orientation = view?.Orientation3;
                        if (math == null || orientation == null) return;
                        var positions = issue.SlotCenter != null ? new[] { issue.StudTip, issue.SlotCenter }
                            : issue.ProjectedLayoutPoint == null ? new[] { issue.Center } : new[] { issue.Center, issue.ProjectedLayoutPoint };
                        var projected = positions.Select(position =>
                        {
                            var point = math.CreatePoint(position) as MathPoint;
                            return (point?.MultiplyTransform(orientation) as MathPoint)?.ArrayData as double[];
                        }).ToArray();
                        if (projected.Any(point => point == null || point.Length < 3)) return;
                        double size = Math.Max(0.008, issue.Radius * 3);
                        model.ViewZoomTo2(projected.Min(point => point[0]) - size, projected.Min(point => point[1]) - size,
                            projected.Min(point => point[2]) - size, projected.Max(point => point[0]) + size,
                            projected.Max(point => point[1]) + size, projected.Max(point => point[2]) + size);
                    }
                    catch (System.Runtime.InteropServices.COMException)
                    {
                        resultView.SetNotice("Không định vị được vị trí. Hãy kiểm tra lại Assembly.");
                    }
                }), sketchNotice);
            }
            catch (OperationCanceledException)
            {
                if (!resultView.IsDisposed) resultView.Fail("Đã dừng kiểm tra.");
            }
            catch (Exception ex)
            {
                if (!resultView.IsDisposed) resultView.Fail(ex.Message);
            }
            finally
            {
                if (previousBusy.HasValue && !solidWorksClosing && swApp != null)
                {
                    try { swApp.CommandInProgress = previousBusy.Value; }
                    catch (System.Runtime.InteropServices.COMException) { }
                }
            }
        }

        private static string GetStudEditModeNotice(ModelDoc2 model)
        {
            if (model.SketchManager.ActiveSketch != null) return "Thoát chế độ sửa Sketch rồi kiểm tra lại.";
            if (!model.IsEditingSelf()) return "Thoát Edit Part hoặc Edit Subassembly rồi kiểm tra lại.";
            return null;
        }

        private void CloseCheckHoleModeChoice()
        {
            if (checkHoleModeChoice == null) return;
            if (ReferenceEquals(checkHoleResultsView, checkHoleModeChoice))
                checkHoleResultsView = checkHoleReportBeforeChoice?.IsDisposed == false ? checkHoleReportBeforeChoice : null;
            checkHoleModeChoice.Dispose();
            checkHoleModeChoice = null;
            checkHoleReportBeforeChoice = null;
        }

        private void CloseStudResults()
        {
            studResultsModel = null;
            if (studResults == null) return;
            if (ReferenceEquals(checkHoleResultsView, studResults)) checkHoleResultsView = null;
            studResults.Dispose();
            studResults = null;
        }

        private void ClearStudInspectionSketch()
        {
            if (studResultsModel == null || solidWorksClosing) return;
            try
            {
                if (Equals(swApp?.ActiveDoc, studResultsModel) && GetStudEditModeNotice(studResultsModel) == null)
                    new CheckAssemblyHole(swApp).ClearStudSketch(studResultsModel);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[CHECK STUD] Không dọn được sketch: " + ex);
                studResults?.SetNotice(ex.Message);
            }
        }

        private void ResetCheckHoleModes()
        {
            CloseCheckHoleModeChoice();
            CloseStudResults();
            assemblyHoleChecker?.CloseResults();
            assemblyHoleChecker = null;
        }
    }
}
