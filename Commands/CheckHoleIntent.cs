using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace ADDIN.Commands
{
    internal enum MissingHoleGeometry { Unverified, Ambiguous, VerifiedBlocked }
    internal enum MissingHoleExisting { None, Possible, Covered }
    internal enum MissingHoleDecision { Undecided, TargetRequiresHole, OneSidedAllowed, Revoke, AcceptReview }
    internal enum MissingHoleVerdict { REVIEW_REQUIRED, UNVERIFIED, EXISTING_NG_HANDLED, ONE_SIDED_OK, MISSING_HOLE_NG, REVIEW_ACCEPTED }

    internal readonly struct MissingHolePoint
    {
        public readonly double X, Y, Z;
        public readonly bool Valid;

        public MissingHolePoint(double[] value)
        {
            Valid = value != null && value.Length >= 3 && value.Take(3).All(Finite);
            X = Valid ? value[0] : 0; Y = Valid ? value[1] : 0; Z = Valid ? value[2] : 0;
        }
        public static bool Finite(double v) { return !double.IsNaN(v) && !double.IsInfinity(v); }
        public double[] Array() { return Valid ? new[] { X, Y, Z } : null; }
        public string Mm { get { return Valid ? string.Format(CultureInfo.InvariantCulture, "{0:0.###}, {1:0.###}, {2:0.###}", X * 1000, Y * 1000, Z * 1000) : ""; } }
        public bool IsNear(MissingHolePoint other, double tolerance)
        {
            double x = X - other.X, y = Y - other.Y, z = Z - other.Z;
            return Valid && other.Valid && x*x + y*y + z*z <= tolerance*tolerance;
        }
        public bool IsParallel(MissingHolePoint other)
        {
            if (!Valid || !other.Valid) return false;
            double xx = X*X + Y*Y + Z*Z, yy = other.X*other.X + other.Y*other.Y + other.Z*other.Z;
            double dot = X*other.X + Y*other.Y + Z*other.Z;
            return xx > 1e-12 && yy > 1e-12 && dot*dot >= xx*yy*0.999996;
        }
    }

    internal sealed class MissingHoleScope
    {
        public readonly string AssemblyKey, Key, Fingerprint;
        public MissingHoleScope(string assemblyKey, string key, string fingerprint)
        { AssemblyKey = assemblyKey; Key = key; Fingerprint = fingerprint; }
    }

    internal sealed class MissingHoleEvidence
    {
        public readonly int Id, ReviewPriority;
        public readonly string Source, Target, Reference, Coverage, ExistingReference;
        internal readonly string ReviewRejection;
        internal string MatingPathGroupKey { get; set; }
        internal string InterferenceGroupKey, DiagnosticReasonCode, ContactGroupKey;
        internal double? LocalInterferenceMm3, AdjacentLayerOffsetMm;
        internal MissingHoleScope ReviewScope;
        internal bool AdjacentOpeningDetected { get; set; }
        public readonly MissingHolePoint Position, TargetLocal, Entry, Exit, Axis;
        public readonly double DiameterMm;
        public readonly MissingHoleGeometry Geometry;
        public readonly MissingHoleExisting Existing;
        public readonly MissingHoleScope Scope;

        public MissingHoleEvidence(int id, string source, string target, double diameterMm,
            double[] position, double[] targetLocal, double[] entry, double[] exit, double[] axis,
            MissingHoleGeometry geometry, int reviewPriority, string coverage, string reference,
            MissingHoleExisting existing, string existingReference, MissingHoleScope scope, string reviewRejection = null)
        {
            Id = id; Source = source; Target = target; DiameterMm = diameterMm;
            Position = new MissingHolePoint(position); TargetLocal = new MissingHolePoint(targetLocal);
            Entry = new MissingHolePoint(entry); Exit = new MissingHolePoint(exit); Axis = new MissingHolePoint(axis);
            Geometry = geometry; ReviewPriority = reviewPriority; Coverage = coverage;
            Reference = reference; Existing = existing; ExistingReference = existingReference; Scope = scope;
            ReviewRejection = reviewRejection;
        }
        public bool CanApprove
        {
            get { return Scope != null && Position.Valid && Axis.Valid && FiniteDiameter
                && Geometry == MissingHoleGeometry.VerifiedBlocked && Existing == MissingHoleExisting.None; }
        }
        internal bool FiniteDiameter { get { return MissingHolePoint.Finite(DiameterMm) && DiameterMm > 0; } }
    }

    internal sealed class MissingHoleResult
    {
        public readonly MissingHoleEvidence Evidence;
        public readonly MissingHoleVerdict Verdict;
        public readonly string ReasonCode, Reason, RuleId, Provenance, ApprovedBy, ApprovedUtc, ValidUntilUtc;
        public readonly int RuleVersion;
        public readonly MissingHoleDecision Intent;

        public MissingHoleResult(MissingHoleEvidence evidence, MissingHoleVerdict verdict, string reasonCode, string reason, MissingHoleRule rule = null)
        {
            Evidence = evidence; Verdict = verdict; ReasonCode = reasonCode; Reason = reason;
            RuleId = rule?.Id; RuleVersion = rule?.Revision ?? 0; Provenance = rule?.Reference;
            ApprovedBy = rule?.ApprovedBy; ApprovedUtc = rule?.ApprovedUtc; ValidUntilUtc = rule?.ValidUntilUtc;
            Intent = rule != null && rule.Active ? rule.Decision : MissingHoleDecision.Undecided;
        }
    }

    internal sealed class MissingHoleSnapshot
    {
        public readonly ReadOnlyCollection<MissingHoleResult> Rows;
        public readonly int NotEnumerated, Confirmed, Review, Unverified, OneSided, Existing;
        public readonly string StoreError;
        public readonly long RuleBookRevision;
        internal readonly long ReviewRevision;
        internal readonly MissingHoleSnapshot BeforeReviewMemory;
        internal readonly int Accepted;

        internal MissingHoleSnapshot(MissingHoleSnapshot original, List<MissingHoleResult> rows, long revision)
        {
            BeforeReviewMemory = original;
            Rows = rows.AsReadOnly();
            ReviewRevision = revision;
            Accepted = rows.Count(r => r.Verdict == MissingHoleVerdict.REVIEW_ACCEPTED);
            Review = rows.Count(r => r.Verdict == MissingHoleVerdict.REVIEW_REQUIRED);
            RuleBookRevision = original.RuleBookRevision;
            StoreError = original.StoreError;
            NotEnumerated = original.NotEnumerated;
            Confirmed = original.Confirmed;
            OneSided = original.OneSided;
            Existing = original.Existing;
            Unverified = original.Unverified;
        }
        public MissingHoleSnapshot(IEnumerable<MissingHoleResult> rows, int notEnumerated, MissingHoleRuleBook book, string error)
        {
            Rows = rows.ToList().AsReadOnly(); NotEnumerated = Math.Max(0, notEnumerated);
            Confirmed = Rows.Count(r => r.Verdict == MissingHoleVerdict.MISSING_HOLE_NG);
            Review = Rows.Count(r => r.Verdict == MissingHoleVerdict.REVIEW_REQUIRED);
            Unverified = Rows.Count(r => r.Verdict == MissingHoleVerdict.UNVERIFIED);
            OneSided = Rows.Count(r => r.Verdict == MissingHoleVerdict.ONE_SIDED_OK);
            Existing = Rows.Count(r => r.Verdict == MissingHoleVerdict.EXISTING_NG_HANDLED);
            StoreError = error; RuleBookRevision = book?.Revision ?? 0;
        }
    }

    internal static class MissingHolePolicy
    {
        internal static MissingHoleSnapshot Evaluate(IEnumerable<MissingHoleEvidence> evidence,
            MissingHoleRuleBook book, string storeError, int notEnumerated, DateTime utcNow)
        {
            var rules = (book?.Rules ?? new List<MissingHoleRule>())
                .ToLookup(r => r.Key, StringComparer.Ordinal);
            var rows = evidence.Select(e => EvaluateOne(e, rules, book, storeError, utcNow)).ToList();
            // At the same physical opening, conflicting decisions never render a red
            // marker. An identical hole reached from two source layers counts once.
            var resolved = rows.Where(r => r.Verdict == MissingHoleVerdict.MISSING_HOLE_NG || r.Verdict == MissingHoleVerdict.ONE_SIDED_OK)
                .GroupBy(r => r.Evidence.Target, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
            var winners = new Dictionary<string, List<MissingHoleResult>>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                if (r.Verdict != MissingHoleVerdict.MISSING_HOLE_NG && r.Verdict != MissingHoleVerdict.ONE_SIDED_OK) continue;
                if (resolved[r.Evidence.Target].Any(other => other.Verdict != r.Verdict && SameOpening(r, other)))
                {
                    rows[i] = Review(r.Evidence, "CONFLICT_SAME_OPENING", "Các quy tắc cho cùng vị trí lỗ mâu thuẫn. Cần kiểm tra lại nguồn.");
                    continue;
                }
                if (r.Verdict != MissingHoleVerdict.MISSING_HOLE_NG) continue;
                List<MissingHoleResult> existing;
                if (!winners.TryGetValue(r.Evidence.Target, out existing)) winners.Add(r.Evidence.Target, existing = new List<MissingHoleResult>());
                var winner = existing.FirstOrDefault(other => SameOpening(r, other));
                if (winner == null) existing.Add(r);
                else rows[i] = new MissingHoleResult(r.Evidence, MissingHoleVerdict.EXISTING_NG_HANDLED, "SAME_OPENING_ALREADY_COUNTED",
                    "Vị trí này đã được báo thiếu lỗ từ " + winner.Evidence.Source + ".");
            }
            return new MissingHoleSnapshot(rows.Select(r => r.Verdict == MissingHoleVerdict.REVIEW_REQUIRED && r.Evidence.ReviewRejection != null
                ? new MissingHoleResult(r.Evidence, MissingHoleVerdict.UNVERIFIED, "MATCHED_ROW_UNVERIFIED", r.Evidence.ReviewRejection)
                : r), notEnumerated, book, storeError);
        }

        private static bool SameOpening(MissingHoleResult a, MissingHoleResult b)
        {
            return a.Evidence.Position.IsNear(b.Evidence.Position, 0.00002)
                && a.Evidence.Axis.IsParallel(b.Evidence.Axis);
        }

        private static MissingHoleResult EvaluateOne(MissingHoleEvidence e, ILookup<string, MissingHoleRule> rules, MissingHoleRuleBook book, string error, DateTime now)
        {
            if (e.Existing == MissingHoleExisting.Covered)
                return new MissingHoleResult(e, MissingHoleVerdict.EXISTING_NG_HANDLED, "MATCHED_EXISTING_NG", "Vị trí đã thuộc " + e.ExistingReference + ".");
            if (!e.Position.Valid || !e.Axis.Valid || !e.FiniteDiameter || e.Geometry == MissingHoleGeometry.Unverified)
                return new MissingHoleResult(e, MissingHoleVerdict.UNVERIFIED, "GEOMETRY_UNVERIFIED", "Chưa xác minh được hình học tại vị trí này.");
            if (e.DiagnosticReasonCode != null)
                return new MissingHoleResult(e, MissingHoleVerdict.UNVERIFIED, e.DiagnosticReasonCode,
                    e.DiagnosticReasonCode.StartsWith("SAME_POINT_", StringComparison.Ordinal) ? "Đã gộp với vị trí cùng lớp."
                    : e.DiagnosticReasonCode == "INTERSECTION_UNVERIFIED" ? "Không đo được giao thoa tại trụ."
                    : e.DiagnosticReasonCode == "NO_LOCAL_INTERFERENCE" ? "Không có giao thoa trong vùng đo tại trụ."
                    : "Chưa xác định được quan hệ lắp của hai chi tiết tại vị trí này.");
            if (e.LocalInterferenceMm3.HasValue)
                return Review(e, "LOCAL_INTERFERENCE", "Trụ đồng tâm với lỗ. Thể tích giao thoa cục bộ "
                    + e.LocalInterferenceMm3.Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)
                    + " mm³. Kiểm tra yêu cầu lắp ghép.");
            if (e.Existing == MissingHoleExisting.Possible)
                return Review(e, "POSSIBLE_EXISTING_NG", "Có thể trùng với " + e.ExistingReference + ". Cần xem lại vị trí đối ứng.");
            if (e.AdjacentLayerOffsetMm.HasValue)
                return Review(e, "OFFSET_ON_ADJACENT_LAYER", "Lỗ trên lớp kế tiếp cùng trục với lỗ đã báo NG. Kiểm tra yêu cầu xuyên qua lớp này.");
            if (e.AdjacentOpeningDetected)
                return Review(e, "ADJACENT_OPENING_REVIEW", "Trục lỗ gặp vật liệu trên lớp đối ứng. Có biên lỗ hoặc rãnh ở gần.");
            if (e.Geometry != MissingHoleGeometry.VerifiedBlocked)
                return Review(e, "GEOMETRY_AMBIGUOUS", "Có dấu hiệu lỗ một phía, nhưng chưa loại trừ lỗ lệch, rãnh, biên hoặc phần vật liệu khác.");
            if (e.Scope == null)
                return Review(e, "UNSAFE_RULE_SCOPE", "Chưa xác định được phạm vi lưu quy tắc. Kiểm tra Assembly/Part đã lưu và cấu hình hiện tại.");
            if (!string.IsNullOrEmpty(error))
                return Review(e, "RULE_STORE_UNAVAILABLE", "Không đọc được quy tắc đã duyệt. Cần kiểm tra lại nguồn.");
            if (book != null && (book.Schema != 1 || book.AssemblyKey != e.Scope.AssemblyKey))
                return Review(e, "RULE_SCOPE_MISMATCH", "Quy tắc không thuộc phiên bản hoặc phạm vi Assembly hiện tại.");
            MissingHoleRule[] choices = rules[e.Scope.Key].ToArray();
            if (choices.Length == 0 && e.ContactGroupKey != null)
                return Review(e, "CONTACT_ARRAY_BLOCKED", "Trục lỗ gặp vật liệu trên tấm tiếp xúc. Cần xác nhận yêu cầu khoan xuyên.");
            if (choices.Length == 0)
                return Review(e, "NO_APPROVED_INTENT", "Part đích có vật liệu trên trục. Chưa có yêu cầu thiết kế đã duyệt cho vị trí này.");
            if (choices.Length != 1)
                return Review(e, "CONFLICTING_RULES", "Có nhiều quy tắc cho cùng vị trí. Cần duyệt lại.");
            var rule = choices[0];
            if (!MissingHoleRuleStore.ValidRule(rule)) return Review(e, "INVALID_DECISION", "Quy tắc hoặc nguồn duyệt không hợp lệ.");
            if (!rule.Active) return Review(e, "RULE_REVOKED", "Quy tắc tại vị trí này đã được hủy.");
            if (!string.Equals(rule.Fingerprint, e.Scope.Fingerprint, StringComparison.Ordinal))
                return Review(e, "RULE_STALE", "Model hoặc vị trí đã thay đổi kể từ khi duyệt. Cần đối chiếu lại.");
            DateTime approved, until;
            if (!MissingHoleRuleBook.TryDates(rule, out approved, out until) || approved > now || until <= now)
                return Review(e, "RULE_EXPIRED_OR_INVALID", "Quy tắc đã hết hiệu lực hoặc ngày duyệt không hợp lệ.");
            if (rule.Decision == MissingHoleDecision.OneSidedAllowed)
                return new MissingHoleResult(e, MissingHoleVerdict.ONE_SIDED_OK, "APPROVED_ONE_SIDED", "Yêu cầu đã duyệt cho phép lỗ một phía: " + rule.Reason, rule);
            if (rule.Decision == MissingHoleDecision.TargetRequiresHole)
                return new MissingHoleResult(e, MissingHoleVerdict.MISSING_HOLE_NG, "APPROVED_TARGET_HOLE_BLOCKED", "Quy tắc yêu cầu lỗ đối ứng; BREP xác nhận vật liệu chặn trục: " + rule.Reason, rule);
            return Review(e, "INVALID_DECISION", "Quy tắc không có kết luận hợp lệ.");
        }

        private static MissingHoleResult Review(MissingHoleEvidence e, string code, string reason)
        { return new MissingHoleResult(e, MissingHoleVerdict.REVIEW_REQUIRED, code, reason); }
    }

    [DataContract]
    internal sealed class MissingHoleRule
    {
        [DataMember(IsRequired = true)] public string Id, Key, Fingerprint, Reference, Reason, ApprovedBy, ApprovedUtc, ValidUntilUtc;
        [DataMember(IsRequired = true)] public int Revision;
        [DataMember(IsRequired = true)] public bool Active;
        [DataMember(IsRequired = true)] public MissingHoleDecision Decision;
    }

    [DataContract]
    internal sealed class MissingHoleRuleBook
    {
        [DataMember(IsRequired = true)] public int Schema = 1;
        [DataMember(IsRequired = true)] public string AssemblyKey;
        [DataMember(IsRequired = true)] public long Revision;
        [DataMember(IsRequired = true)] public List<MissingHoleRule> Rules = new List<MissingHoleRule>();

        internal static bool TryDates(MissingHoleRule rule, out DateTime approved, out DateTime until)
        {
            bool a = DateTime.TryParseExact(rule.ApprovedUtc, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out approved);
            bool b = DateTime.TryParseExact(rule.ValidUntilUtc, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out until);
            return a && b && approved.Kind == DateTimeKind.Utc && until.Kind == DateTimeKind.Utc && until > approved;
        }
    }

    internal sealed class MissingHoleRuleStore
    {
        private const int MaxRules = 4000;
        private const int MaxBytes = 4 * 1024 * 1024;
        private readonly string root;
        public MissingHoleRuleStore(string root) { this.root = root; }
        public static MissingHoleRuleStore ForUser()
        {
            return new MissingHoleRuleStore(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "XToolPro", "CheckHole", "ApprovedIntent"));
        }

        internal static string Hash(params string[] values)
        {
            var text = new StringBuilder();
            foreach (string raw in values)
            {
                string s = raw ?? "";
                text.Append(s.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(s);
            }
            using (var sha = SHA256.Create()) return Hex(sha.ComputeHash(Encoding.UTF8.GetBytes(text.ToString())));
        }
        internal static string Hex(byte[] value) { return BitConverter.ToString(value).Replace("-", ""); }
        private static bool ValidHash(string value) { return value != null && value.Length == 64 && value.All(c => (c >= '0' && c <= '9') || (c >= 'A' && c <= 'F')); }
        private string BookPath(string assemblyKey)
        {
            if (!ValidHash(assemblyKey)) throw new InvalidDataException("Không xác định được phạm vi Assembly.");
            return Path.Combine(root, assemblyKey + ".json");
        }
        private static DataContractJsonSerializer Serializer() { return new DataContractJsonSerializer(typeof(MissingHoleRuleBook)); }

        public MissingHoleRuleBook Read(string assemblyKey)
        {
            string path = BookPath(assemblyKey);
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (stream.Length <= 0 || stream.Length > MaxBytes) throw new InvalidDataException("Kích thước file quy tắc không hợp lệ.");
                    var book = (MissingHoleRuleBook)Serializer().ReadObject(stream);
                    if (book == null || book.Schema != 1 || book.AssemblyKey != assemblyKey || book.Revision < 1 || book.Rules == null || book.Rules.Count > MaxRules
                        || book.Rules.Any(r => !ValidRule(r))) throw new InvalidDataException("File quy tắc sai phiên bản, phạm vi hoặc dữ liệu.");
                    return book;
                }
            }
            catch (FileNotFoundException) { return new MissingHoleRuleBook { AssemblyKey = assemblyKey }; }
            catch (DirectoryNotFoundException) { return new MissingHoleRuleBook { AssemblyKey = assemblyKey }; }
        }

        internal static bool ValidRule(MissingHoleRule r)
        {
            Guid id; DateTime from, to;
            return r != null && Guid.TryParseExact(r.Id, "N", out id) && r.Revision > 0 && ValidHash(r.Key) && ValidHash(r.Fingerprint)
                && (r.Decision == MissingHoleDecision.TargetRequiresHole || r.Decision == MissingHoleDecision.OneSidedAllowed
                    || r.Decision == MissingHoleDecision.AcceptReview)
                && ValidText(r.Reference, 300) && ValidText(r.Reason, 500) && ValidText(r.ApprovedBy, 180)
                && MissingHoleRuleBook.TryDates(r, out from, out to);
        }
        private static bool ValidText(string s, int limit) { return !string.IsNullOrWhiteSpace(s) && s.Length <= limit && !s.Any(char.IsControl); }

        public MissingHoleRuleBook Apply(string assemblyKey, long expectedRevision, IEnumerable<MissingHoleScope> scopes,
            MissingHoleDecision decision, string reference, string reason, string actor, DateTime utcNow)
        {
            string path = BookPath(assemblyKey);
            var changes = scopes.GroupBy(x => x.Key, StringComparer.Ordinal).Select(g => g.Single()).ToArray();
            if (changes.Length == 0 || changes.Length > 100 || changes.Any(x => x.AssemblyKey != assemblyKey || !ValidHash(x.Key) || !ValidHash(x.Fingerprint))
                || !ValidText(reference, 300) || !ValidText(reason, 500) || !ValidText(actor, 180) || utcNow.Kind != DateTimeKind.Utc
                || (decision != MissingHoleDecision.TargetRequiresHole && decision != MissingHoleDecision.OneSidedAllowed
                    && decision != MissingHoleDecision.Revoke && decision != MissingHoleDecision.AcceptReview))
                throw new InvalidDataException("Cần chọn vị trí, quyết định, nguồn và lý do hợp lệ.");
            Directory.CreateDirectory(root);
            using (var mutex = new Mutex(false, @"Local\XToolPro.CheckHole.Intent." + Hash(Path.GetFullPath(path).ToUpperInvariant())))
            {
                bool held = false;
                try
                {
                    try { held = mutex.WaitOne(1500); } catch (AbandonedMutexException) { held = true; }
                    if (!held) throw new IOException("File quy tắc đang được cập nhật. Thử lại sau.");
                    var book = Read(assemblyKey);
                    if (book.Revision != expectedRevision) throw new InvalidOperationException("Quy tắc đã đổi từ phiên khác. Hãy kiểm tra lại trước khi lưu.");
                    foreach (var scope in changes)
                    {
                        var old = book.Rules.Where(r => r.Key == scope.Key).OrderByDescending(r => r.Revision).FirstOrDefault();
                        if (decision == MissingHoleDecision.Revoke && old == null) throw new InvalidOperationException("Dòng đã chọn chưa có quy tắc để hủy.");
                        book.Rules.RemoveAll(r => r.Key == scope.Key);
                        book.Rules.Add(new MissingHoleRule { Id = old?.Id ?? Guid.NewGuid().ToString("N"), Key = scope.Key,
                            Fingerprint = scope.Fingerprint, Revision = checked((old?.Revision ?? 0) + 1), Active = decision != MissingHoleDecision.Revoke,
                            Decision = decision == MissingHoleDecision.Revoke ? old.Decision : decision, Reference = reference, Reason = reason,
                            ApprovedBy = actor, ApprovedUtc = utcNow.ToString("O", CultureInfo.InvariantCulture),
                            ValidUntilUtc = utcNow.AddYears(1).ToString("O", CultureInfo.InvariantCulture) });
                    }
                    if (book.Rules.Count > MaxRules) throw new InvalidDataException("Đã đạt giới hạn quy tắc của Assembly.");
                    book.Revision = checked(book.Revision + 1);
                    string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            Serializer().WriteObject(stream, book);
                            if (stream.Length > MaxBytes) throw new InvalidDataException("File quy tắc vượt giới hạn kích thước.");
                            stream.Flush(true);
                        }
                        if (File.Exists(path)) File.Replace(tmp, path, null);
                        else File.Move(tmp, path);
                    }
                    finally { if (File.Exists(tmp)) File.Delete(tmp); }
                    return book;
                }
                finally { if (held) mutex.ReleaseMutex(); }
            }
        }
    }
}
