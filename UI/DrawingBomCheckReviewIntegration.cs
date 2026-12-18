using System;
using System.Windows.Forms;
using ADDIN.Commands;

namespace ADDIN
{
    public partial class BomTaskPaneControl
    {
        private UI.DrawingBomCheckReviewForm drawingBomReviewForm;

        private void ShowDrawingBomCheckReview(DrawingBatchCheckResult result)
        {
            if (drawingBomCommandInProgress || result == null || result.ProcessedCount == 0) return;
            if (drawingBomReviewForm != null && !drawingBomReviewForm.IsDisposed) drawingBomReviewForm.Close();
            drawingBomReviewForm = new UI.DrawingBomCheckReviewForm(
                result,
                NavigateDrawingCheckResult,
                requests => drawingBomChecker.ExecuteSharedUnitMerges(requests, result),
                (drawingPath, assemblyPath) => drawingBomChecker.OpenModelOrDrawingForInspection(drawingPath, assemblyPath),
                drawingPath => drawingBomChecker.ReadCurrentAibanTableSnapshot(drawingPath, result.BomUnitCatalog),
                request => drawingBomChecker.ExecuteDirectAibanTableEdit(request, result));
            drawingBomReviewForm.PositionOnScreen(Screen.FromControl(this).WorkingArea);
            drawingBomReviewForm.FormClosed += (sender, args) => drawingBomReviewForm = null;
            drawingBomReviewForm.Show(this);
            drawingBomReviewForm.Activate();
        }

        private void NavigateDrawingCheckResult(DrawingCheckItemResult item, DrawingBomFieldResult field)
        {
            if (drawingBomCommandInProgress || item == null) return;
            if (drawingBomChecker == null)
                throw new InvalidOperationException("Chưa kết nối CHECK DRAWING với SOLIDWORKS.");
            if (field != null)
                drawingBomChecker.NavigateToDrawingField(item.DrawingPath, field);
            else
                drawingBomChecker.OpenDrawingForReview(item.DrawingPath).ViewZoomtofit2();
        }

        private void CloseDrawingBomCheckReview()
        {
            if (drawingBomReviewForm != null && !drawingBomReviewForm.IsDisposed) drawingBomReviewForm.Close();
        }
    }
}
