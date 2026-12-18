using System;
using System.Diagnostics;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using ADDIN.UI.AutoFrameJoint;

namespace ADDIN.Commands.AutoFrameJoint
{
    /// <summary>
    /// Native PropertyManager entry for exactly two Part occurrences.
    /// Read-only Analyze, original Ghost, and user-triggered KEEP / KEEP-CUT TEMPORARY
    /// Boolean both-frame cut candidates. Explicit OK applies the validated plan
    /// as native Cut features after page close. Does not Save; unverified rules are refused.
    /// </summary>
    public static class AutoFrameJointCommandEntry
    {
        // Parse only explicit field prefixes from the already-computed report.
        // Never repeat B-rep analysis simply to display PMP summary.
        private static string FriendlyResult(bool success,string technical,bool applying)
        {
            string value=technical??String.Empty;
            if(success)
            {
                var cover=System.Text.RegularExpressions.Regex.Match(value,@"Frame(?: ngắn)?\s+([AB])\s+che",System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                string coverText=cover.Success?" Frame "+cover.Groups[1].Value.ToUpperInvariant()+" che; khe hở nhỏ nhất 0,10 mm.":" Khe hở nhỏ nhất 0,10 mm.";
                string message=applying?"Đã tạo vết cắt theo hình xem trước. Các chi tiết chưa được lưu.":
                    "Đã tạo xem trước."+coverText+" Kiểm tra vết cắt; nhấn dấu tích để áp dụng hoặc dấu X để hủy.";
                if(!applying&&(value.IndexOf("Mép hở",StringComparison.OrdinalIgnoreCase)>=0||value.IndexOf("còn hở",StringComparison.OrdinalIgnoreCase)>=0||
                    value.IndexOf("chưa đo",StringComparison.OrdinalIgnoreCase)>=0))
                    message+=" Có mép chưa được xác nhận che kín; hãy kiểm tra vùng giao.";
                return message;
            }
            if(applying&&(value.IndexOf("ROLLBACK_UNVERIFIED",StringComparison.OrdinalIgnoreCase)>=0||value.IndexOf("chưa xác minh hoàn tác",StringComparison.OrdinalIgnoreCase)>=0))
                return "Cắt chưa hoàn tất và chưa xác nhận khôi phục được chi tiết. Không lưu thay đổi; hãy kiểm tra và hoàn tác trước khi tiếp tục.";
            if(value.IndexOf("equal",StringComparison.OrdinalIgnoreCase)>=0||value.IndexOf("bằng nhau",StringComparison.OrdinalIgnoreCase)>=0)
                return "Hai Frame có chiều dài bằng nhau. Chọn bên che ở mục Bên che khi hai Frame bằng nhau, rồi nhấn Xem trước vết cắt.";
            if(value.IndexOf("PREVIEW_REQUIRED",StringComparison.OrdinalIgnoreCase)>=0||value.IndexOf("cần Preview",StringComparison.OrdinalIgnoreCase)>=0||
                value.IndexOf("Preview trước",StringComparison.OrdinalIgnoreCase)>=0)
                return "Hãy nhấn Xem trước vết cắt và kiểm tra kết quả trước khi nhấn dấu tích để áp dụng.";
            if(value.IndexOf("PREVIEW_STALE",StringComparison.OrdinalIgnoreCase)>=0||value.IndexOf("source changed",StringComparison.OrdinalIgnoreCase)>=0||
                value.IndexOf("nguồn đã",StringComparison.OrdinalIgnoreCase)>=0)
                return "Hình học hoặc lựa chọn đã thay đổi. Nhấn Xem trước vết cắt để kiểm tra lại.";
            if(value.IndexOf("bận",StringComparison.OrdinalIgnoreCase)>=0||value.IndexOf("busy",StringComparison.OrdinalIgnoreCase)>=0||
                value.IndexOf("cleanup",StringComparison.OrdinalIgnoreCase)>=0)
                return "Lệnh đang xử lý. Hãy chờ xong rồi thử lại.";
            if(!applying&&(value.IndexOf("UNVERIFIED",StringComparison.OrdinalIgnoreCase)>=0||value.IndexOf("UNSUPPORTED",StringComparison.OrdinalIgnoreCase)>=0))
                return "Chưa xác định được vết cắt phù hợp cho cặp Frame này. Hãy kiểm tra lại vị trí giao; chi tiết chưa được cắt.";
            return applying?"Chưa hoàn tất cắt. Hãy giữ phiên hiện tại và kiểm tra log Auto Frame Joint.":
                "Chưa tạo được hình xem trước. Hãy chọn lại hai Frame và thử lại; thông tin lỗi đã được ghi vào log.";
        }

        private static string ReportField(string report, string prefix)
        {
            if (String.IsNullOrEmpty(report)) return String.Empty;
            string[] lines = report.Split(new[] { '\r', '\n' },
                                         StringSplitOptions.RemoveEmptyEntries);
            foreach (string line in lines)
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith(prefix, StringComparison.Ordinal))
                    return trimmed.Substring(prefix.Length).Trim();
            }
            return String.Empty;
        }

        private static AutoFrameJointSelectionPage activePage;
        private static bool opening;
        internal static bool IsCommandActive => opening || (activePage != null && activePage.IsCommandActive);

        public static void Open(ISldWorks app)
        {
            if (app == null)
                throw new ArgumentNullException(nameof(app));
            if (opening || (activePage != null && activePage.IsOpen))
                return;

            Trace.WriteLine("[AFJ-R52] stage=COMMAND_OPEN MVID=" + typeof(AutoFrameJointCommandEntry).Assembly.ManifestModule.ModuleVersionId);
            opening = true;
            var manager = AutoFrameJointGhostSessionManager.Shared;
            Guid pageToken = Guid.Empty;
            bool sessionStarted = false;
            bool cleanupNotifiedByPage = false;

            try
            {
                // Capture the source Assembly BEFORE creating the PMP.
                ModelDoc2 sourceAssembly = app.ActiveDoc as ModelDoc2;
                if (sourceAssembly == null ||
                    sourceAssembly.GetType() !=
                        (int)swDocumentTypes_e.swDocASSEMBLY)
                    throw new InvalidOperationException(
                        "Hãy mở Assembly trước khi chạy Auto Frame Joint.");

                string beginMessage;
                if (!manager.TryBegin(app, sourceAssembly, out pageToken,
                                      out beginMessage))
                {
                    string recovery;
                    if (manager.TryDescribeRecovery(out recovery) &&
                        !String.IsNullOrWhiteSpace(recovery))
                        beginMessage += " " + recovery;

                    throw new InvalidOperationException(beginMessage);
                }
                sessionStarted = true;

                AutoFrameJointSelectionPage page = null;
                page = new AutoFrameJointSelectionPage(
                        app,
                        (frameA, frameB) =>
                        {
                            string report = AutoFrameJointReadOnlyProbe
                                .AnalyzePair(app, sourceAssembly, frameA, frameB);
                            Trace.WriteLine("[AFJ-READONLY] " + report);
                            if (report.StartsWith("ERROR", StringComparison.Ordinal))
                                return "Lỗi phân tích – xem Output.";
                            if (report.StartsWith("UNSUPPORTED", StringComparison.Ordinal) ||
                                report.StartsWith("UNAVAILABLE", StringComparison.Ordinal))
                                return "Frame chưa được hỗ trợ – xem Output.";
                            if (report.StartsWith("NEEDS_SELECTION", StringComparison.Ordinal))
                                return "Hãy chọn lại hai Frame hợp lệ.";
                            if (report.Contains("RESULT: NEEDS_REVIEW") ||
                                report.Contains("ROLE: NEEDS_REVIEW") ||
                                report.Contains("ROLE: EQUAL_OR_AMBIGUOUS"))
                                return "Chưa xác định rõ trục / chiều dài – xem Output.";
                            string jointState = ReportField(report, "JOINT_STATUS:");
                            if (!String.IsNullOrEmpty(jointState))
                            {
                                string angle = ReportField(report, "JOINT_INTERIOR_ANGLE_DEG:").Split(' ')[0];
                                string xyz = ReportField(report, "JOINT_XYZ_MM:");
                                string gap = ReportField(report, "JOINT_FINITE_AXIS_GAP_MM:");
                                string inside = ReportField(report,
                                    "JOINT_NEAR_POINTS_INSIDE_SPANS:");
                                string role = ReportField(report, "ROLE:");
                                return "Đã tính giao góc 3D – CHƯA CẮT PART." + "\n" +
                                    "Góc giao trong: " + angle + "°" + "\n" +
                                    "Điểm gần nhất XYZ: " + xyz + " mm" + "\n" +
                                    "Độ lệch 2 trục: " + gap + " mm" + "\n" +
                                    "Trong chiều dài: " + inside +
                                    " | " + jointState + "\n" +
                                    "Dài/ngắn: " + role;
                            }
                            if (report.Contains("ROLE: A = LONG / B = SHORT") ||
                                report.Contains("ROLE: B = LONG / A = SHORT"))
                                return "Đã ước lượng dài/ngắn; chưa tính được giao điểm.";
                            return "Chưa xác nhận kết quả – xem Output.";
                        },
                        (frameA, frameB) =>
                        {
                            // Called ONLY when the user clicks Xem trạng thái A/B.
                            // Do not call this from selection-change callbacks.
                            string status;
                            bool ok = manager.TryShow(pageToken, frameA,
                                                      frameB, out status);
                            Trace.WriteLine("[AFJ-GHOST] " +
                                            (ok ? "SHOW " : "ERROR ") + status);
                            return status;
                        },
                        (frameA, frameB, candidate) =>
                        {
                            // Explicit button only. Boolean construction and
                            // Display3 are on SOLIDWORKS UI STA via Ghost owner.
                            string status;
                            Trace.WriteLine("[AFJ-R52] stage=ENTRY_PREVIEW_BEGIN token=" + pageToken.ToString("N") + " candidate=" + candidate);
                            bool ok = manager.TryShowCutCandidate(
                                pageToken, frameA, frameB, candidate, out status);
                            Trace.WriteLine("[AFJ-R52] stage=ENTRY_PREVIEW_END token=" + pageToken.ToString("N") + " success=" + ok + " status=" + status);
                            Trace.WriteLine("[AFJ-CUT-CANDIDATE] " +
                                (ok ? "SHOW " : "ERROR ") + status);
                            page.RecordPreviewOutcome(ok);
                            return FriendlyResult(ok,status,false);
                        },
                        () =>
                        {
                            // PropertyManager.AfterClose calls this BEFORE
                            // onClosed; leave the stable Shared manager alive
                            // if Hide fails or the source Assembly is inactive.
                            cleanupNotifiedByPage = true;
                            string status;
                            bool ok = manager.CloseFromPage(pageToken, out status);
                            Trace.WriteLine("[AFJ-GHOST] AfterClose " +
                                            (ok ? "CLEAN " : "PENDING ") + status);
                        },
                        p =>
                        {
                            if (Object.ReferenceEquals(activePage, p))
                                activePage = null;
                        },
                        (frameA, frameB) =>
                        {
                            string status;
                            bool applied;
                            // AFJ-APPLY-NOTIFICATION-PERF-20261022
                            var applyTimer = Stopwatch.StartNew();
                            try { applied = manager.TryApplyCut(pageToken, frameA, frameB, out status); }
                            catch (Exception ex)
                            {
                                applied=false;
                                status="Không áp dụng Cut; xem log AFJ-APPLY. " + ex.Message;
                                Trace.WriteLine("[AFJ-APPLY] ENTRY_EXCEPTION HRESULT=0x" + ex.HResult.ToString("X8") + " " + ex);
                            }
                            finally
                            {
                                Trace.WriteLine("[AFJ-APPLY-PERF] phase=session_apply ms=" + applyTimer.ElapsedMilliseconds);
                            }
                            Trace.WriteLine("[AFJ-APPLY] ENTRY success=" + applied + " " + status);
                            status=FriendlyResult(applied,status,true);
                            bool notify = !applied;
                            if (notify)
                            {
                                var notificationTimer = Stopwatch.StartNew();
                                try
                                {
                                    app.SendMsgToUser2(status,
                                        applied ? (int)swMessageBoxIcon_e.swMbInformation : (int)swMessageBoxIcon_e.swMbStop,
                                        (int)swMessageBoxBtn_e.swMbOk);
                                }
                                catch (Exception ex) { Trace.WriteLine("[AFJ-APPLY] Result notification unavailable " + ex.Message); }
                                finally
                                {
                                    Trace.WriteLine("[AFJ-APPLY-PERF] phase=result_notification ms=" + notificationTimer.ElapsedMilliseconds + " shown=True");
                                }
                            }
                            else
                            {
                                // AFJ-APPLY-STATUSBAR-20261022
                                var statusTimer = Stopwatch.StartNew();
                                bool statusShown=false;
                                try
                                {
                                    var frame = app.Frame() as IFrame;
                                    if (frame != null) { frame.SetStatusBarText(status); statusShown=true; }
                                }
                                catch (Exception ex) { Trace.WriteLine("[AFJ-APPLY] Nonmodal status unavailable " + ex.Message); }
                                finally
                                {
                                    Trace.WriteLine("[AFJ-APPLY-PERF] phase=result_notification ms=" + statusTimer.ElapsedMilliseconds +
                                        " shown=" + statusShown + " modal=False channel=status_bar");
                                }
                            }
                            return status;
                        },
                        choice =>
                        {
                            string status;bool ok=manager.TrySetEqualLengthCover(pageToken,choice,out status);
                            Trace.WriteLine("[AFJ-R77] ENTRY_COVER_POLICY choice="+choice+" success="+ok+" "+status);
                            return ok?null:FriendlyResult(false,status,false);
                        },
                        () =>
                        {
                            string status;
                            bool cleared = manager.TryClear(pageToken, out status);
                            Trace.WriteLine("[AFJ-R52] SELECTION_PREVIEW_HIDE success=" + cleared + " " + status);
                            return cleared ? null : "Lựa chọn đã đổi. Chưa ẩn được bản xem trước cũ. Đóng Auto Frame Joint rồi mở lại.";
                        });

                activePage = page;
                page.Show();
            }
            catch
            {
                // Page creation/Show may throw before AfterClose is invoked.
                // Never abandon a registered Session in this case.
                if (sessionStarted && !cleanupNotifiedByPage)
                {
                    try
                    {
                        string status;
                        bool ok = manager.CloseFromPage(pageToken, out status);
                        Trace.WriteLine("[AFJ-GHOST] Open rollback " +
                                        (ok ? "CLEAN " : "PENDING ") + status);
                    }
                    catch (Exception cleanupError)
                    {
                        Trace.WriteLine("[AFJ-GHOST] Open rollback failed: " +
                                        cleanupError);
                    }
                }

                if (activePage != null && !activePage.IsOpen)
                    activePage = null;

                throw;
            }
            finally
            {
                opening = false;
            }
        }
    }
}
