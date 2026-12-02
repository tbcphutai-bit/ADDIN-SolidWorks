using System;
using System.IO;
using System.Windows.Forms;
using ADDIN.UI;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ADDIN.Commands
{
    public partial class ThaoTacBomTaskPane
    {
        private CompletedCheckReviewForm sheetCheckReview;
        internal bool HasActiveCheckReview => sheetCheckReview != null && !sheetCheckReview.IsDisposed;

        private void ShowDfTkCheckReview(KetQuaSoSanhDfTk result)
        {
            if (result == null) return;
            ShowCompletedCheckReview(BomCheckReviewAdapter.FromDfTk(result), NavigateDfTkCheckResult);
        }

        private void ShowSheetCheckReview(UraOmoteCheckResult ura, KegakiCheckResult kegaki, bool interrupted = false)
        {
            CompletedCheckReviewData data = SheetCheckReviewAdapter.Create(ura, kegaki);
            if (interrupted && !data.Canceled)
            {
                data.Canceled = true;
                data.Message = "Đã dừng; chỉ hiển thị phần đã kiểm tra. " + data.Message.Replace("Đã kiểm tra xong. ", "");
            }
            ShowCompletedCheckReview(data, NavigateSheetCheckResult);
        }

        private void ShowCompletedCheckReview(CompletedCheckReviewData data,
            Action<CompletedCheckReviewItem, CompletedCheckReviewField> navigate)
        {
            if (data.Items.Count == 0) { lblStatus.Text = data.Message; return; }
            CloseCheckResultReview();
            CompletedCheckReviewForm form = null;
            data.ExportReport = () => CompletedCheckExcelExporter.Prompt(data, form);
            form = new CompletedCheckReviewForm(data, navigate);
            sheetCheckReview = form;
            form.PositionOnScreen(Screen.FromControl(invoker).WorkingArea);
            form.FormClosed += (sender, args) => { if (ReferenceEquals(sheetCheckReview, sender)) sheetCheckReview = null; };
            form.Show(invoker);
            form.Activate();
            lblStatus.Text = data.Message;
        }

        public void CloseCheckResultReview()
        {
            var form = sheetCheckReview; sheetCheckReview = null;
            if (form != null && !form.IsDisposed) { form.Close(); form.Dispose(); }
        }

        private void NavigateDfTkCheckResult(CompletedCheckReviewItem item, CompletedCheckReviewField field)
        {
            if (checkInProgress) throw new InvalidOperationException("Đang chạy kiểm tra; hãy đợi lệnh hoàn tất.");
            if (swApp == null || item == null) return;
            var target = field?.Target as BomCheckNavigation ?? item.Target as BomCheckNavigation;
            if (string.IsNullOrWhiteSpace(item.Path) || !File.Exists(item.Path))
                throw new FileNotFoundException("Không tìm thấy tệp đã kiểm tra: " + item.Path);
            var model = swApp.GetOpenDocumentByName(item.Path) as ModelDoc2;
            if (model == null)
            {
                int errors = 0, warnings = 0;
                model = swApp.OpenDoc6(item.Path, (int)swDocumentTypes_e.swDocPART,
                    (int)(swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly),
                    target?.Configuration ?? "", ref errors, ref warnings) as ModelDoc2;
                if (model == null) throw new InvalidOperationException("Không mở được tệp. Mã lỗi: " + errors);
            }
            int activationErrors = 0;
            swApp.ActivateDoc3(model.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activationErrors);
            var activeModel = swApp.ActiveDoc as ModelDoc2;
            if (activeModel == null || !string.Equals(activeModel.GetPathName(), item.Path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Không kích hoạt được đúng tệp của kết quả đã chọn.");
            if (target != null && !string.IsNullOrWhiteSpace(target.Configuration))
            {
                var active = model.ConfigurationManager.ActiveConfiguration;
                if (active == null || !string.Equals(active.Name, target.Configuration, StringComparison.OrdinalIgnoreCase))
                {
                    if (!model.ShowConfiguration2(target.Configuration))
                        throw new InvalidOperationException("Đã mở chi tiết nhưng không chuyển được sang cấu hình " + target.Configuration + ".");
                }
            }
            model.ViewZoomtofit2();
        }

        private void NavigateSheetCheckResult(CompletedCheckReviewItem item, CompletedCheckReviewField field)
        {
            if (checkInProgress) throw new InvalidOperationException("Đang chạy kiểm tra; hãy đợi lệnh hoàn tất.");
            if (swApp == null || item == null) return;
            if (string.IsNullOrWhiteSpace(item.Path) || !File.Exists(item.Path))
                throw new FileNotFoundException("Không tìm thấy tệp chi tiết đã kiểm tra.");
            string partPath = Path.GetFullPath(item.Path);
            if (CheckPartWorkingCopy.IsOwnedPath(partPath))
                throw new InvalidOperationException("Đường dẫn kết quả trỏ vào bản sao kiểm tra. Hãy mở chi tiết gốc từ BOM.");
            var model = swApp.GetOpenDocumentByName(partPath) as ModelDoc2;
            if (model == null)
            {
                int errors = 0, warnings = 0;
                model = swApp.OpenDoc6(partPath, (int)swDocumentTypes_e.swDocPART,
                    (int)swOpenDocOptions_e.swOpenDocOptions_Silent,
                    "", ref errors, ref warnings) as ModelDoc2;
                if (model == null) throw new InvalidOperationException("Chưa mở được chi tiết. Mã lỗi: " + errors);
            }
            if (!string.Equals(model.GetPathName(), partPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("SOLIDWORKS trả về một chi tiết khác với tệp đã chọn.");
            int activationErrors = 0;
            swApp.ActivateDoc3(model.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activationErrors);
            model = swApp.ActiveDoc as ModelDoc2;
            if (model == null || !string.Equals(model.GetPathName(), partPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Không kích hoạt được đúng chi tiết đã chọn.");

            if (model.IsOpenedViewOnly())
                throw new InvalidOperationException("Chi tiết đang ở chế độ chỉ xem. Hãy đóng chi tiết này và mở lại để chỉnh sửa.");
            if (model.IsOpenedReadOnly() && (!model.SetReadOnlyState(false) || model.IsOpenedReadOnly()))
                throw new InvalidOperationException("SOLIDWORKS chưa cấp quyền ghi cho chi tiết. Hãy kiểm tra quyền tệp và các phiên khác đang mở tệp.");

            var target = field?.Target as SheetCheckNavigation;
            if (target != null && !string.IsNullOrWhiteSpace(target.BendName))
            {
                Feature feature = ((PartDoc)model).FeatureByName(target.BendName) as Feature;
                if (feature == null || !feature.Select2(false, -1))
                    throw new InvalidOperationException("Đã mở chi tiết nhưng chưa tìm thấy cạnh " + target.BendName + " trong cấu hình đang mở.");
                model.ViewZoomToSelection();
            }
            else model.ViewZoomtofit2();
        }
    }
}
