using System.Diagnostics;
using System.IO;
#if DEBUG
using System;
using System.Text;
#endif

namespace ADDIN.Commands
{
    public sealed partial class CheckAssemblyHole
    {
#if DEBUG
        [ThreadStatic]
        private static StreamWriter detailLog;

        private static StreamWriter OpenDetailLog()
        {
            try
            {
                string folder = Path.Combine(Path.GetTempPath(), "TAI TOOL", "Check Hole");
                Directory.CreateDirectory(folder);
                string path = Path.Combine(folder, "check-hole-" + Guid.NewGuid().ToString("N") + ".log");
                var log = new StreamWriter(path, false, new UTF8Encoding(false), 32768);
                Debug.WriteLine("[CHECK HOLE ASSY] DETAIL_LOG " + path);
                return log;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Debug.WriteLine("[CHECK HOLE ASSY] DETAIL_LOG unavailable: " + ex.Message);
                return null;
            }
        }

        private static void CloseDetailLog(StreamWriter previous)
        {
            StreamWriter log = detailLog;
            detailLog = previous;
            DisposeDetailLog(log);
        }

        private static void DisposeDetailLog(StreamWriter log)
        {
            try { log?.Dispose(); }
            catch (IOException ex) { Debug.WriteLine("[CHECK HOLE ASSY] DETAIL_LOG close failed: " + ex.Message); }
        }
#endif

        // A large scan emits thousands of details. Visual Studio handles each
        // Debug.WriteLine synchronously on the thread running SOLIDWORKS.
        [Conditional("DEBUG")]
        private static void WriteDetail(string message)
        {
#if DEBUG
            try { detailLog?.WriteLine(message); }
            catch (IOException ex)
            {
                CloseDetailLog(null);
                Debug.WriteLine("[CHECK HOLE ASSY] DETAIL_LOG write failed: " + ex.Message);
            }
#endif
        }
    }
}
