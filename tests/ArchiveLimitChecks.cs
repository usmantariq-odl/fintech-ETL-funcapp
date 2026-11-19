using CSVReader;
using System.IO.Compression;

internal static class ArchiveLimitChecks
{
    public static int Run()
    {
        int passed = 0;
        void Check(bool ok, string text) { if (!ok) throw new Exception(text); }
        foreach (var extension in new[] { ".zip", ".tgz" })
        {
            var root = Path.Combine(Path.GetTempPath(), "ArchiveLimitChecks", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var source = Path.Combine(root, "source"); Directory.CreateDirectory(source);
                var files = new[] { "PSL.csv", "TIN.csv", "CON.csv" }.Select(n => Path.Combine(source, n)).ToArray();
                foreach (var file in files) File.WriteAllText(file, "12345678");
                var archive = Path.Combine(root, "test" + extension);
                ArchiveFiles.Create(archive, files, source);
                var limits = new ArchiveExtractionLimits(3, 8, 24, 100000);
                Check(ArchiveFiles.Extract(archive, Path.Combine(root, "ok"), limits).Length == 3, "Exact limits must be accepted.");
                foreach (var test in new[] {
                    (limits with { MaxEntries = 2 }, "EtlArchiveMaxEntries", "3", "2"),
                    (limits with { MaxEntryBytes = 7 }, "EtlArchiveMaxEntryBytes", "8", "7"),
                    (limits with { MaxTotalBytes = 23 }, "EtlArchiveMaxTotalBytes", "24", "23"),
                    (limits with { MaxInputBytes = 1 }, "EtlArchiveMaxInputBytes", new FileInfo(archive).Length.ToString(), "1") })
                {
                    try { ArchiveFiles.Extract(archive, Path.Combine(root, Guid.NewGuid().ToString("N")), test.Item1); throw new Exception("Oversized archive accepted."); }
                    catch (InvalidDataException ex)
                    {
                        Check(ex.Message.Contains(test.Item2) && ex.Message.Contains("observed=" + test.Item3)
                            && ex.Message.Contains("limit=" + test.Item4), "Diagnostic must identify setting, observed value and limit: " + ex.Message);
                    }
                    passed++;
                }
                passed++; Console.WriteLine("PASS archive limits: " + extension + " boundaries and diagnostics");
            }
            finally { Directory.Delete(root, true); }
        }
        var names = new[] { "EtlArchiveMaxEntries", "EtlArchiveMaxEntryBytes", "EtlArchiveMaxTotalBytes", "EtlArchiveMaxInputBytes" };
        var saved = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var n in names) Environment.SetEnvironmentVariable(n, null);
            var defaults = ArchiveExtractionLimits.Load();
            Check(defaults.MaxEntries == 1000 && defaults.MaxEntryBytes == 100000000 && defaults.MaxTotalBytes == 250000000, "Legacy defaults changed.");
            foreach (var n in names) Environment.SetEnvironmentVariable(n, "1234");
            Check(ArchiveExtractionLimits.Load() == new ArchiveExtractionLimits(1234, 1234, 1234, 1234), "Settings not loaded.");
            foreach (var n in names)
            {
                foreach (var bad in new[] { "0", "-1", "oops", "9223372036854775808" })
                {
                    Environment.SetEnvironmentVariable(n, bad);
                    try { ArchiveExtractionLimits.Load(); throw new Exception("Invalid config accepted: " + n); }
                    catch (InvalidOperationException ex) { Check(ex.Message.Contains(n), "Wrong setting diagnosed."); }
                }
                Environment.SetEnvironmentVariable(n, "1234");
            }
            Environment.SetEnvironmentVariable("EtlArchiveMaxEntryBytes", "1235");
            try { ArchiveExtractionLimits.Load(); throw new Exception("Inconsistent limits accepted."); }
            catch (InvalidOperationException) { }
            passed++; Console.WriteLine("PASS archive limits: environment configuration validation");
        }
        finally { foreach (var n in names) Environment.SetEnvironmentVariable(n, saved[n]); }
        return passed;
    }
}
