using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ADDIN.Commands
{
    internal static class NameStudFeatureCommand
    {
        internal static string Run(ISldWorks app)
        {
            var model = app?.ActiveDoc as ModelDoc2;
            if (!(model is PartDoc)) throw new InvalidOperationException("Mở Part chứa Boss-Extrude cần đặt tên.");
            if (model.IsOpenedReadOnly() || model.IsOpenedViewOnly()) throw new InvalidOperationException("Part đang mở chỉ đọc.");
            if (model.SketchManager.ActiveSketch != null) throw new InvalidOperationException("Thoát sửa Sketch rồi chọn Boss-Extrude trên cây.");

            var selection = model.SelectionManager as SelectionMgr;
            int count = selection?.GetSelectedObjectCount2(-1) ?? 0;
            if (count == 0) throw new InvalidOperationException("Chọn Boss-Extrude gốc trên cây của Part.");

            var selected = new List<Feature>();
            for (int i = 1; i <= count; i++)
            {
                var feature = selection.GetSelectedObject6(i, -1) as Feature;
                if (feature == null || !CheckStudInterference.IsBossExtrusion(feature))
                    throw new InvalidOperationException("Chỉ chọn Boss-Extrude gốc của stud trên cây.");
                if (!CheckStudInterference.HasStudShaft(feature))
                    throw new InvalidOperationException(feature.Name + " không có mặt trụ lồi hợp lệ để kiểm tra stud.");
                if (!selected.Any(item => app.IsSame(item, feature) == (int)swObjectEquality.swObjectSame)) selected.Add(feature);
            }

            var changes = new List<(Feature Feature, string Original)>();
            var newNames = new List<string>();
            var manager = model.FeatureManager;
            try
            {
                foreach (var feature in selected)
                {
                    string original = feature.Name;
                    if (CheckStudInterference.IsStudName(original)) continue;
                    string name = NextStudName(manager);
                    changes.Add((feature, original));
                    feature.Name = name;
                    if (!string.Equals(feature.Name, name, StringComparison.Ordinal))
                        throw new InvalidOperationException("SOLIDWORKS chưa chấp nhận tên " + name + ".");
                    newNames.Add(name);
                }
                if (changes.Count == 0) return "Các feature đã có tên スタッド.";
                if (!model.EditRebuild3()) throw new InvalidOperationException("Không cập nhật được cây feature sau khi đổi tên.");
                model.SetSaveFlag();
            }
            catch
            {
                foreach (var change in Enumerable.Reverse(changes))
                {
                    try { change.Feature.Name = change.Original; }
                    catch (Exception ex) { Debug.WriteLine("[STUD NAME] Restore failed: " + change.Original + " " + ex.Message); }
                }
                if (changes.Count > 0)
                {
                    try { model.EditRebuild3(); }
                    catch (Exception ex) { Debug.WriteLine("[STUD NAME] Restore tree failed: " + ex.Message); }
                }
                throw;
            }
            return "Đã đặt tên " + string.Join(", ", newNames) + ".";
        }

        private static string NextStudName(FeatureManager manager)
        {
            string stem = CheckStudInterference.StudFeatureName;
            for (int index = 1; index <= 10000; index++)
            {
                string candidate = index == 1 ? stem : stem + index.ToString(CultureInfo.InvariantCulture);
                if (!manager.IsNameUsed((int)swNameType_e.swFeatureName, candidate)) return candidate;
            }
            throw new InvalidOperationException("Không tìm được tên スタッド chưa sử dụng.");
        }
    }
}
