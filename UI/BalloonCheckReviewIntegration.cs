using System;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using ADDIN.Commands;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ADDIN
{
    public partial class BomTaskPaneControl
    {
        private UI.BalloonCheckReviewForm balloonReviewForm;

        private void ShowBalloonCheckReview(BalloonCheckResult result)
        {
            if (result == null || (result.TotalUnits == 0 && result.BomRowCount == 0))
                return;

            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => ShowBalloonCheckReview(result)));
                return;
            }

            try
            {
                if (balloonReviewForm != null && !balloonReviewForm.IsDisposed)
                    balloonReviewForm.Close();

                balloonReviewForm = new UI.BalloonCheckReviewForm(result, NavigateBalloonCheckResult);
                balloonReviewForm.PositionOnScreen(Screen.FromControl(this).WorkingArea);
                balloonReviewForm.FormClosed += (sender, args) => balloonReviewForm = null;
                balloonReviewForm.Show(this);
                balloonReviewForm.Activate();
                balloonReviewForm.BringToFront();
            }
            catch (Exception ex)
            {
                MessageBox.Show("Không thể hiển thị bảng kết quả Check Balloon:\n" + ex.Message,
                    "Check Balloon", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void NavigateBalloonCheckResult(UnitBalloonCheckResult unit, BalloonCheckErrorRow row)
        {
            if (drawingBomCommandInProgress || unit == null)
                return;

            try
            {
                if (string.IsNullOrWhiteSpace(unit.DrawingPath) || !File.Exists(unit.DrawingPath))
                    throw new FileNotFoundException("Không tìm thấy Drawing đã kiểm tra: " + unit.DrawingPath);

                var model = swApp.GetOpenDocumentByName(unit.DrawingPath) as ModelDoc2;
                if (model == null)
                {
                    int errors = 0, warnings = 0;
                    model = swApp.OpenDoc6(
                        unit.DrawingPath,
                        (int)swDocumentTypes_e.swDocDRAWING,
                        (int)(swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_LoadModel),
                        "",
                        ref errors,
                        ref warnings) as ModelDoc2;

                    if (model == null)
                        throw new InvalidOperationException("Không mở được Drawing; error=" + errors);
                }

                int activationErrors = 0;
                swApp.ActivateDoc3(model.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activationErrors);

                DrawingDoc drawingDoc = model as DrawingDoc;
                if (row != null && !string.IsNullOrWhiteSpace(row.DrawingView) && row.DrawingView != "(Chưa có)")
                {
                    string firstView = row.DrawingView
                        .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                        .FirstOrDefault()?.Trim();

                    if (!string.IsNullOrWhiteSpace(firstView) && drawingDoc != null)
                    {
                        try { drawingDoc.ActivateView(firstView); }
                        catch { }
                        try { model.Extension.SelectByID2(firstView, "DRAWINGVIEW", 0, 0, 0, false, 0, null, 0); }
                        catch { }
                    }
                }
                else
                {
                    model.ViewZoomtofit2();
                }
            }
            catch (Exception error)
            {
                lblStatus.Text = "CHECK BALLOON: " + error.Message;
            }
        }

        private void CloseBalloonCheckReview()
        {
            if (balloonReviewForm != null && !balloonReviewForm.IsDisposed)
                balloonReviewForm.Close();
        }
    }
}
