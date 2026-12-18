using System;

namespace ADDIN.Commands
{
    // Presentation-only policy. It MUST NOT alter NG verdicts or CAD geometry.
    // Verdicts are already decided by the Check Hole evidence/intent engine.
    internal enum CheckHoleUiVerdict
    {
        Ng,
        Review,
        OneSidedOk,
        MatchedOk,
        ExistingNgHandled,
        Unverified,
        Unmatched
    }

    internal sealed class CheckHoleUiCounts
    {
        public int MatchedPairs { get; private set; }
        public int StackNg { get; private set; }
        public int PatternNg { get; private set; }
        public int MissingHoleNg { get; private set; }
        public int Review { get; private set; }
        public int Unverified { get; private set; }
        public int OneSidedOk { get; private set; }
        public bool PartialCoverage { get; private set; }

        public int TotalNg { get { return StackNg + PatternNg + MissingHoleNg; } }

        public CheckHoleUiCounts(int matchedPairs, int stackNg, int patternNg,
            int missingHoleNg, int review, int unverified, int oneSidedOk, bool partialCoverage = false)
        {
            MatchedPairs = NonNegative(matchedPairs);
            StackNg = NonNegative(stackNg);
            PatternNg = NonNegative(patternNg);
            MissingHoleNg = NonNegative(missingHoleNg);
            Review = NonNegative(review);
            Unverified = NonNegative(unverified);
            OneSidedOk = NonNegative(oneSidedOk);
            PartialCoverage = partialCoverage;
        }

        private static int NonNegative(int n) { return Math.Max(0, n); }
    }

    internal static class CheckHoleUiPolicy
    {
        public static CheckHoleUiCounts FromReport(CheckHoleReport report)
        {
            if (report == null) return null;
            MissingHoleSnapshot intent = report.MissingIntent;
            return new CheckHoleUiCounts(report.StackCount - report.NgStacks, report.NgStacks,
                report.PatternNg, intent?.Confirmed ?? report.MissingHoles, report.ReviewCount,
                intent?.Unverified ?? 0, intent?.OneSided ?? 0,
                report.PartRelations?.IsPartial == true || (intent?.NotEnumerated ?? 0) > 0);
        }

        public static CheckHoleUiVerdict Verdict(CheckHoleReportRow row)
        {
            if (row.IsReview) return CheckHoleUiVerdict.Review;
            switch (row.MissingIntent?.Verdict)
            {
                case MissingHoleVerdict.MISSING_HOLE_NG: return CheckHoleUiVerdict.Ng;
                case MissingHoleVerdict.REVIEW_REQUIRED: return CheckHoleUiVerdict.Review;
                case MissingHoleVerdict.ONE_SIDED_OK: return CheckHoleUiVerdict.OneSidedOk;
                case MissingHoleVerdict.REVIEW_ACCEPTED: return CheckHoleUiVerdict.MatchedOk;
                case MissingHoleVerdict.EXISTING_NG_HANDLED: return CheckHoleUiVerdict.ExistingNgHandled;
                case MissingHoleVerdict.UNVERIFIED: return CheckHoleUiVerdict.Unverified;
                default: return row.CanMark ? CheckHoleUiVerdict.Ng
                    : row.Status == "OK" ? CheckHoleUiVerdict.MatchedOk : CheckHoleUiVerdict.Unmatched;
            }
        }

        public static int Priority(CheckHoleUiVerdict verdict)
        {
            switch (verdict)
            {
                case CheckHoleUiVerdict.Ng: return 0;
                case CheckHoleUiVerdict.Review: return 1;
                case CheckHoleUiVerdict.Unverified: return 2;
                case CheckHoleUiVerdict.ExistingNgHandled: return 3;
                case CheckHoleUiVerdict.OneSidedOk: return 4;
                case CheckHoleUiVerdict.MatchedOk: return 5;
                default: return 6;
            }
        }

        public static bool NeedsUserDecision(CheckHoleUiVerdict verdict)
        {
            return verdict == CheckHoleUiVerdict.Review;
        }

        public static bool IsConfirmedNg(CheckHoleUiVerdict verdict)
        {
            return verdict == CheckHoleUiVerdict.Ng;
        }

        public static string Summary(CheckHoleUiCounts counts)
        {
            if (counts == null) return "Chưa có kết quả kiểm tra.";
            return string.Format("{0} NG · {1} cần xem · {2} cặp OK", counts.TotalNg, counts.Review, counts.MatchedPairs);
        }

        public static string Breakdown(CheckHoleUiCounts counts)
        {
            return string.Format("Stack {0} · Pattern {1} · Thiếu lỗ {2}\n{3} cụm OK · {4} một phía OK · {5} chưa xác minh",
                counts.StackNg, counts.PatternNg, counts.MissingHoleNg, counts.MatchedPairs, counts.OneSidedOk, counts.Unverified);
        }

        public static string Guidance(CheckHoleUiCounts counts)
        {
            if (counts == null) return "Mở Assembly và nhấn Check Hole để kiểm tra.";
            if (counts.PartialCoverage) return "Phạm vi quét còn thiếu. Xem các dòng chưa xác minh.";
            return "Chọn dòng để định vị. Bấm đúp hoặc Enter để xem chi tiết.";
        }
    }
}
