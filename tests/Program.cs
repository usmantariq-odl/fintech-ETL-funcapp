using CSVReader;
using log4net;
using System.Formats.Tar;
using System.IO.Compression;
using CSVReader.models;
using System.Transactions;
using FintechEtl.FunctionApp;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

if(args.Contains("--live-alson-check")){LiveAlsonChecks.Run();return;}
if(args.Contains("--live-alson-tank-product-check")){LiveAlsonTankProductChecks.Run(args[1]);return;}
if(args.Contains("--live-alson-transaction-product-check")){LiveAlsonTransactionProductChecks.Run(args[1]);return;}
if(args.Contains("--live-alson-failure-audit-check")){LiveAlsonFailureAuditChecks.Run(args[1]);return;}
if(args.Contains("--live-alson-diagnostics-check")){LiveAlsonDiagnosticChecks.Run();return;}

if (args.Contains("--email-outbox-check"))
{
    await LiveEmailOutboxCheck.Run();
    return;
}

if (args.Contains("--checkpoint-sql-check"))
{
    LiveCheckpointSqlCheck.Run();
    return;
}

if (args.Contains("--large-csv-sql-check"))
{
    LiveSqlBatchCheck.Run(args);
    return;
}

if (args.Contains("--live-provisioning-check"))
{
    await LiveProvisioningCheck.Run();
    return;
}

var log = LogManager.GetLogger("RegressionTests");
int passed = ArchiveLimitChecks.Run() + SqlBatchChecks.Run() + SftpRecoveryChecks.Run() + SiteFolderAdoptionChecks.Run() + AlsonChecks.Run() + AlsonArchiveChecks.Run() + AlsonWorkerChecks.Run() + EmailDeliveryChecks.Run();
void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
void Throws<T>(Action action) where T : Exception
{
    try { action(); } catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}.");
}
void Test(string name, Action<string> action)
{
    var root = Path.Combine(Path.GetTempPath(), "FintechEtlRegression", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try { action(root); passed++; Console.WriteLine($"PASS {name}"); }
    finally { Directory.Delete(root, true); }
}
string Make(string root, string extension, params (string Name, string Text)[] entries)
{
    var source = Path.Combine(root, "source");
    Directory.CreateDirectory(source);
    var files = new List<string>();
    foreach (var entry in entries)
    {
        var path = Path.Combine(source, entry.Name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, entry.Text);
        files.Add(path);
    }
    var archive = Path.Combine(root, "60000520261019120000" + extension);
    ArchiveFiles.Create(archive, files, source);
    return archive;
}

foreach (var extension in new[] { ".zip", ".tgz", ".tar.gz" })
{
    Test($"{extension}: core and price response order", root =>
    {
        var archive = Make(root, extension, ("TAS.csv", "data"), ("PPD.csv", "data"), ("TDD.csv", "data"), ("TIN.csv", "data"), ("PSL.csv", "data"),
            ("PCH-600005.csv", "data"), ("GRP-600005.csv", "data"), ("PCD-600005.csv", "data"), ("PCA-600005.csv", "data"), ("RESFPR.csv", "data"));
        var backend = new FakeBackend();
        var result = new FtpConnectivity(log, backend).ProcessArchive(archive, "/Unprocessed/600005/input/" + Path.GetFileName(archive), "600005", _ => { });
        Check(result.Result == EtlResult.Processed, "Archive should succeed.");
        Check(backend.Calls.Select(ArchiveFiles.CsvOrder).SequenceEqual(Enumerable.Range(0, 10)), "Processor order differs from main ETL.");
    });
    Test($"{extension}: mixed result, filtered outputs and replay", root =>
    {
        var archive = Make(root, extension, ("nested/PSL.csv", "data"), ("TIN.csv", "data"), ("other.csv", "preserve"));
        var backend = new FakeBackend { Fail = "TIN.csv" };
        var processor = new FtpConnectivity(log, backend);
        var result = processor.ProcessArchive(archive, "/Unprocessed/600005/input/test" + extension, "600005", _ => { });
        Check(result.Result == EtlResult.Partial && result.Outputs.Count == 2, "Partial routing missing.");
        var good = ArchiveFiles.Extract(result.Outputs[0].LocalPath, Path.Combine(root, "good"));
        var bad = ArchiveFiles.Extract(result.Outputs[1].LocalPath, Path.Combine(root, "bad"));
        Check(good.Length == 2 && bad.Length == 1 && Path.GetFileName(bad[0]) == "TIN.csv", "Filtered archive contents wrong.");
        var count = backend.Calls.Count;
        var retryRoot = Path.Combine(root, "retry"); Directory.CreateDirectory(retryRoot);
        var retry = Path.Combine(retryRoot, Path.GetFileName(archive)); File.Copy(archive, retry);
        var replay = processor.ProcessArchive(retry, "/Unprocessed/600005/input/test" + extension, "600005", _ => { });
        Check(replay.Result == EtlResult.Partial && backend.Calls.Count == count + 1, "Retry must skip committed CSVs and retry the failed CSV.");
    });
    Test($"{extension}: regenerated marker and hourly window", root =>
    {
        var archive = Make(root, extension, ("PSL.csv", "regenerated\nsite_id,grade_id\n600005,1\n"));
        var backend = new FakeBackend();
        var result = new FtpConnectivity(log, backend).ProcessArchive(archive, "/Unprocessed/600005/input/regen" + extension, "600005", _ => { });
        Check(result.Result == EtlResult.Regenerated && result.Outputs.Select(o => o.Folder).SequenceEqual(new[] { "RegeneratedFile", "Processed" }), "Regenerated routing missing.");
        Check(backend.Regeneration == new DateTime(2026, 10, 19, 12, 0, 0), "Regenerated timestamp wrong.");
        Check(File.ReadAllText(Path.Combine(root, "extracted", "PSL.csv")).StartsWith("regenerated"), "Source marker mutated.");
    });
    Test($"{extension}: unconfigured CON forwarding", root =>
    {
        var archive = Make(root, extension, ("CON-600005.csv", "config"), ("PSL.csv", "data"));
        var backend = new FakeBackend { Configured = false };
        var forwarded = new List<string>();
        var result = new FtpConnectivity(log, backend).ProcessArchive(archive, "/Unprocessed/600005/input/test", "600005", f => forwarded.Add(f));
        Check(result.Result == EtlResult.NotConfigured && forwarded.Count == 1 && backend.Calls.Count == 0, "Unconfigured behavior wrong.");
    });
}
Test("All failed CSVs route to exception", root =>
{
    var archive = Make(root, ".tgz", ("TIN.csv", "data"));
    var backend = new FakeBackend { Fail = "TIN.csv" };
    var result = new FtpConnectivity(log, backend).ProcessArchive(archive, "/input/allfailed", "600005", _ => { });
    Check(result.Result == EtlResult.Failed && result.Outputs.Single().Folder == "ExceptionFile", "All-failed route wrong.");
});
Test("Missing regenerated timestamp rejected before writes", root =>
{
    var archive = Make(root, ".tgz", ("TIN.csv", "regenerated\ndata"));
    var invalid = Path.Combine(root, "600005bad.tgz"); File.Move(archive, invalid);
    var backend = new FakeBackend();
    Throws<InvalidDataException>(() => new FtpConnectivity(log, backend).ProcessArchive(invalid, "/input/bad", "600005", _ => { }));
    Check(backend.Calls.Count == 0, "Bad regenerated name wrote data.");
});
Test("Regeneration retry skips completed CSVs", root =>
{
    var archive = Make(root, ".zip", ("PSL.csv", "regenerated\ndata"));
    var backend = new FakeBackend { FailRegeneration = true };
    var processor = new FtpConnectivity(log, backend);
    Throws<RetryableEtlException>(() => processor.ProcessArchive(archive, "/input/regen", "600005", _ => { }));
    var count = backend.Calls.Count;
    var retryRoot = Path.Combine(root, "retry"); Directory.CreateDirectory(retryRoot);
    var retry = Path.Combine(retryRoot, Path.GetFileName(archive)); File.Copy(archive, retry);
    backend.FailRegeneration = false;
    var result = processor.ProcessArchive(retry, "/input/regen", "600005", _ => { });
    Check(result.Result == EtlResult.Regenerated && backend.Calls.Count == count, "Retry repeated CSV writes.");
});
Test("CON configuration failure retains input for retry", root =>
{
    var archive = Make(root, ".zip", ("CON-600005.csv", "config"));
    var backend = new FakeBackend();
    Throws<RetryableEtlException>(() => new FtpConnectivity(log, backend).ProcessArchive(archive, "/input/con", "600005", _ => throw new RetryableEtlException("Missing path")));
    Check(backend.Status("/input/con") == "Retry", "CON delivery failure was terminal.");
});
Test("MagLink stock levels and deliveries, retries and inactive site", root =>
{
    var backend = new FakeBackend(); var processor = new FtpConnectivity(log, backend);
    foreach (var name in new[] { "stockLevels.csv", "deliveries.csv" })
    {
        var file = Path.Combine(root, name); File.WriteAllText(file, "data");
        var result = processor.ProcessMagLink(file, "/MagLink/600005/" + name, "600005");
        Check(result.Outputs.Single().Folder == "MagLinkProcessed", "MagLink route wrong.");
        var count = backend.Calls.Count;
        processor.ProcessMagLink(file, "/MagLink/600005/" + name, "600005");
        Check(backend.Calls.Count == count, "MagLink move retry duplicated writes.");
        backend.Configured = false;
        Check(processor.ProcessMagLink(file, "/other/" + name, "600005").Result == EtlResult.NotConfigured, "Inactive MagLink site processed.");
        backend.Configured = true;
    }
});
Test("ZIP traversal, absolute paths, duplicate names and links rejected", root =>
{
    foreach (var name in new[] { "../escape.csv", "/absolute.csv", "C:/absolute.csv", "folder/../../escape.csv", "folder\\..\\escape.csv", "link.csv", "duplicate.csv" })
    {
        var zipPath = Path.Combine(root, Guid.NewGuid() + ".zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry(name);
            if (name == "link.csv") entry.ExternalAttributes = 0xA000 << 16;
            using (var writer = new StreamWriter(entry.Open())) writer.Write("data");
            if (name == "duplicate.csv") zip.CreateEntry(name);
        }
        Throws<InvalidDataException>(() => ArchiveFiles.Extract(zipPath, Path.Combine(root, Guid.NewGuid().ToString())));
    }
});
Test("TAR symlinks rejected and standard ./ paths supported", root =>
{
    var link = Path.Combine(root, "link.tgz");
    using (var output = File.Create(link))
    using (var gzip = new GZipStream(output, CompressionLevel.Optimal))
    using (var writer = new TarWriter(gzip))
        writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "link.csv") { LinkName = "../outside.csv" });
    Throws<InvalidDataException>(() => ArchiveFiles.Extract(link, Path.Combine(root, "bad")));
    var normal = Path.Combine(root, "normal.tgz");
    using (var output = File.Create(normal))
    using (var gzip = new GZipStream(output, CompressionLevel.Optimal))
    using (var writer = new TarWriter(gzip))
    using (var content = new MemoryStream("data"u8.ToArray()))
        writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "./nested/TIN.csv") { DataStream = content });
    Check(ArchiveFiles.Extract(normal, Path.Combine(root, "good")).Length == 1, "Standard TAR path rejected.");
});
Test("ZIP entry count limit, corrupt ZIP and TGZ", root =>
{
    var path = Path.Combine(root, "many.zip");
    using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        for (int i = 0; i <= ArchiveFiles.MaxEntries; i++) zip.CreateEntry($"{i}.csv");
    Throws<InvalidDataException>(() => ArchiveFiles.Extract(path, Path.Combine(root, "many")));
    foreach (var ext in new[] { ".zip", ".tgz" })
    {
        var corrupt = Path.Combine(root, "corrupt" + ext); File.WriteAllText(corrupt, "not an archive");
        Throws<InvalidDataException>(() => ArchiveFiles.Extract(corrupt, Path.Combine(root, Guid.NewGuid().ToString())));
    }
});
Test("Cross-site payload rejected before DAL access", root =>
{
    var file = Path.Combine(root, "PPD.csv"); File.WriteAllText(file, "site_id,pay_sale_id\n999999,1\n");
    Throws<InvalidDataException>(() => new LegacyEtlBackend(log).ValidateCsv(file, "600005"));
    File.WriteAllText(file, "site_id,pay_sale_id\n600005,1\n");
    new LegacyEtlBackend(log).ValidateCsv(file, "600005");
});
Test("RESFPR rejects cross-site exchange ID before SQL", root =>
{
    var file = Path.Combine(root, "RESFPR.csv"); File.WriteAllText(file, "file_exchange_id,status,fusion_id\n999999_100_42,OK,123\n");
    Throws<InvalidDataException>(() => new PriceWritebackResponseProcessor(log, 600005).ProcessResFpr(file));
});
Test("UTF8 BOM cannot bypass CSV site validation", root =>
{
    var file = Path.Combine(root, "PPD.csv");
    File.WriteAllText(file, "site_id,pay_sale_id\n999999,1\n", new System.Text.UTF8Encoding(true));
    Throws<InvalidDataException>(() => new LegacyEtlBackend(log).ValidateCsv(file, "600005"));
});
Test("Oversized declared ZIP entry rejected before extraction", root =>
{
    var archive = Make(root, ".zip", ("PSL.csv", "data"));
    var bytes = File.ReadAllBytes(archive);
    for (int i = 0; i < bytes.Length - 28; i++)
        if (bytes[i] == 0x50 && bytes[i + 1] == 0x4B && bytes[i + 2] == 1 && bytes[i + 3] == 2)
        {
            BitConverter.GetBytes((int)ArchiveFiles.MaxEntryBytes + 1).CopyTo(bytes, i + 24);
            break;
        }
    File.WriteAllBytes(archive, bytes);
    Throws<InvalidDataException>(() => ArchiveFiles.Extract(archive, Path.Combine(root, "unsafe")));
});
Test("Stable cross-platform SQL file keys and supported names", _ =>
{
    Check(DAL.RemoteFileKey("/Unprocessed/600005/input/a.tgz") == DAL.RemoteFileKey("\\Unprocessed\\600005\\input\\a.tgz"), "OS changes file identity.");
    foreach (var extension in new[] { ".ZIP", ".tgz", ".tar.gz" })
        Check(ArchiveFiles.IsValidName("123", "12320261019120000" + extension), "Variable-length site name rejected.");
    Check(!ArchiveFiles.IsValidName("600005", "other.tgz") && !ArchiveFiles.IsSupported("a.zip.part-1"), "Invalid name accepted.");
    Check(ArchiveFiles.DuplicateName("600005test.tar.gz", 2) == "600005test_2.tar.gz", "Compound archive extension lost on duplicates.");
});
Test("Dover archives use Pakistan time and an inclusive future timestamp allowance", _ =>
{
    const string site = "007174";
    var now = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero); // 14:30 PKT
    var tolerance = TimeSpan.FromMinutes(20);
    foreach (var extension in new[] { ".zip", ".tgz", ".tar.gz" })
    {
        Check(ArchiveFiles.FutureTimestamp(site + "20261201144500" + extension, site, now, tolerance) == null,
            "A file 15 minutes ahead must proceed.");
        Check(ArchiveFiles.FutureTimestamp(site + "20261201145000" + extension, site, now, tolerance) == null,
            "A file exactly 20 minutes ahead must proceed.");
        Check(ArchiveFiles.FutureTimestamp(site + "20261201145001_1" + extension, site, now, tolerance) == new DateTime(2026, 12, 1, 14, 50, 1),
            "A file just beyond the allowance must be rejected, including a replay suffix.");
        Check(ArchiveFiles.FutureTimestamp(site + "20270101120000" + extension, site, now, tolerance).HasValue,
            "A 2027 filename must be rejected when checked in December 2026.");
    }
    Check(ArchiveFiles.FutureTimestamp(site + "20261130143000.zip", site, now, tolerance) == null,
        "A historical file must still be eligible for replay.");
    Check(ArchiveFiles.FutureTimestamp(site + "legacy.zip", site, now, tolerance) == null,
        "A legacy filename without a parseable timestamp must retain its previous handling.");
    var beforeMidnight = new DateTimeOffset(2026, 12, 1, 18, 55, 0, TimeSpan.Zero); // 23:55 PKT
    Check(ArchiveFiles.FutureTimestamp("12320261202001500.tgz", "123", beforeMidnight, tolerance) == null,
        "The allowance must cross midnight and support variable-length site IDs.");
    Check(ArchiveFiles.FutureTimestamp("12320261202001501.tgz", "123", beforeMidnight, tolerance).HasValue,
        "A file beyond the allowance across midnight must be rejected.");
});
Test("Split archive copy failure never deletes input", _ =>
{
    var calls = new List<string>();
    var outcome = new EtlOutcome(EtlResult.Partial, [new("good.tgz", "Processed"), new("bad.tgz", "ExceptionFile")]);
    Throws<IOException>(() => ArchivePublisher.Publish(outcome, "original.tgz",
        o => { calls.Add(o.Folder); if (o.Folder == "ExceptionFile") throw new IOException("Test upload failure"); },
        o => calls.Add("move"), () => calls.Add("delete")));
    Check(calls.SequenceEqual(new[] { "Processed", "ExceptionFile" }), "Input removed before both copies succeeded.");
    calls.Clear();
    ArchivePublisher.Publish(outcome, "original.tgz", o => calls.Add(o.Folder), o => calls.Add("move"), () => calls.Add("delete"));
    Check(calls.SequenceEqual(new[] { "Processed", "ExceptionFile", "delete" }), "Partial publication order wrong.");
});
Test("Regenerated archive copy completes before input move", _ =>
{
    var outcome = new EtlOutcome(EtlResult.Regenerated, [new("original.zip", "RegeneratedFile"), new("original.zip", "Processed")]);
    var calls = new List<string>();
    ArchivePublisher.Publish(outcome, "original.zip", o => calls.Add("copy:" + o.Folder), o => calls.Add("move:" + o.Folder), () => calls.Add("delete"));
    Check(calls.SequenceEqual(new[] { "copy:RegeneratedFile", "move:Processed" }), "Regenerated publication order wrong.");
});
Test("CSV writes commit on success and roll back on data failure", root =>
{
    var archive = Make(root, ".tgz", ("PSL.csv", "data"), ("TIN.csv", "data"));
    var backend = new FakeBackend { Fail = "TIN.csv" };
    new FtpConnectivity(log, backend).ProcessArchive(archive, "/input/atomic", "600005", _ => { });
    Check(backend.Committed == 1 && backend.RolledBack == 1, "Per-CSV transaction boundaries missing.");
});
Test("MagLink typed rows support large files, quoted products and empty results", _ =>
{
    var stock = new FintechTankLevelsForMagLinkModel { OmniSiteId = 10, ibank = 600005, Tank = 1, OmniAssetId_Tank = 42,
        ProductId = "Dealer's diesel", ProductNumber = 2, QTY = 12.5f, DateTime = new DateTime(2026, 10, 19, 12, 0, 0) };
    var rows = DAL.BuildMagLinkStockTable(Enumerable.Repeat(stock, 2001), 99);
    Check(rows.Rows.Count == 2001 && (string)rows.Rows[0]["Product_ID"] == "Dealer's diesel" && (float)rows.Rows[0]["Product_Volume"] == 12.5f, "Stock bulk rows changed values.");
    var delivery = new FintechTankDeliveryForMagLinkModel { StartDateTime = stock.DateTime, EndDateTime = stock.DateTime.AddHours(1), ProductId = stock.ProductId, ProductNumber = 2 };
    var deliveries = DAL.BuildMagLinkDeliveryTable([delivery], null);
    Check((TimeSpan)deliveries.Rows[0]["time_start"] == TimeSpan.FromHours(12) && deliveries.Rows[0]["ProcessedFileID"] == DBNull.Value, "Delivery mapping wrong.");
    Check(DAL.BuildMagLinkStockTable([], null).Rows.Count == 0, "Empty filtered result not supported.");
});
Test("CON container folder names match the existing consumer layout", _ =>
{
    var store = new FakeConFileStore();
    ConFileDelivery.PrepareFolders(store);
    ConFileDelivery.PrepareFolders(store);
    Check(store.Directories.SetEquals(new[] { "/ConfigurationUpdate", "/Discarded", "/Exception", "/Processed", "/Unprocessed" }), "CON folder structure differs from the provided layout.");
});
Test("Incoming CON files land directly in Unprocessed", root =>
{
    var file = Path.Combine(root, "CON-600005.csv"); File.WriteAllText(file, "configuration");
    var store = new FakeConFileStore();
    var path = ConFileDelivery.Deliver(store, file, "/Unprocessed");
    Check(path == "/Unprocessed/CON-600005.csv" && store.Files[path] == "configuration", "CON went to the wrong folder.");
    Check(store.Files.Keys.All(p => !p.Contains(".part-")), "Temporary delivery file remained after publication.");
    Check(File.Exists(file), "Local source was deleted before the archive pipeline completed.");
});
Test("Duplicate CON files are preserved in duplicate with numbered suffixes", root =>
{
    var file = Path.Combine(root, "CON-600005.csv"); File.WriteAllText(file, "new");
    var store = new FakeConFileStore();
    store.Files["/Unprocessed/CON-600005.csv"] = "original";
    store.Files["/Unprocessed/duplicate/CON-600005.csv"] = "first duplicate";
    var path = ConFileDelivery.Deliver(store, file, "/Unprocessed");
    Check(path == "/Unprocessed/duplicate/CON-600005_1.csv" && store.Files[path] == "new", "Numbered duplicate path wrong.");
    Check(store.Files["/Unprocessed/CON-600005.csv"] == "original", "Original CON was overwritten.");
});
Test("Failed CON publication removes temporary files and retains source", root =>
{
    var file = Path.Combine(root, "CON-600005.csv"); File.WriteAllText(file, "data");
    var store = new FakeConFileStore { FailRename = true };
    Throws<IOException>(() => ConFileDelivery.Deliver(store, file, "/Unprocessed"));
    Check(store.Files.Count == 0 && File.Exists(file), "Failed delivery lost input or exposed a partial file.");
    Throws<InvalidDataException>(() => ConFileDelivery.Deliver(store, Path.Combine(root, "PSL.csv"), "/Unprocessed"));
});
Test("Settings follow the database environment variable and validate SQL configuration", _ =>
{
    var overrides = new Dictionary<string, string>
    {
        ["EtlDryRun"] = "true", ["SftpPassword"] = "test", ["SftpHostKeySha256"] = "SHA256:test",
        ["FintechSqlConnectionString"] = "Server=test;Initial Catalog=FintechStressTesting;Integrated Security=true;",
        ["ConSftpUsername"] = "fintechsftpdata.con-files.sftpadmin", ["ConSftpDestinations"] = "/Unprocessed",
        ["SftpUsername"] = "fintechsftpdata.sftpadmin", ["MagLinkSftpRoot"] = "", ["EtlWorkerCount"] = "3", ["EtlMinimumFileAgeSeconds"] = "60",
        ["EtlFutureTimestampToleranceMinutes"] = null
    };
    var saved = overrides.Keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
    try
    {
        foreach (var item in overrides) Environment.SetEnvironmentVariable(item.Key, item.Value);
        var settings = EtlSettings.Load();
        Check(settings.Username != settings.ConUsername && settings.ConDestinations.SequenceEqual(new[] { "/Unprocessed" }), "CON container connection mixed with source.");
        Check(settings.FutureTimestampTolerance == TimeSpan.FromMinutes(20), "Default future timestamp allowance changed.");
        Environment.SetEnvironmentVariable("EtlFutureTimestampToleranceMinutes", "5");
        Check(EtlSettings.Load().FutureTimestampTolerance == TimeSpan.FromMinutes(5), "Future timestamp allowance did not load from configuration.");
        Environment.SetEnvironmentVariable("EtlFutureTimestampToleranceMinutes", "-1");
        Throws<InvalidOperationException>(() => EtlSettings.Load());
        Environment.SetEnvironmentVariable("EtlFutureTimestampToleranceMinutes", null);
        foreach (var database in new[] { "FintechStressTesting", "FintechStagDB", "AnotherEtlDatabase" })
            foreach (var dryRun in new[] { "true", "false" })
            {
                Environment.SetEnvironmentVariable("EtlDryRun", dryRun);
                var connection = $"Server=test;Database={database};Integrated Security=true;";
                Environment.SetEnvironmentVariable("FintechSqlConnectionString", connection);
                settings = EtlSettings.Load();
                Check(settings.SqlDatabase == database && settings.SqlConnectionString == connection,
                    "Changing only the connection-string environment variable did not switch the database.");
            }
        Environment.SetEnvironmentVariable("ConSftpUsername", null);
        Throws<InvalidOperationException>(() => EtlSettings.Load());
        Environment.SetEnvironmentVariable("ConSftpUsername", overrides["ConSftpUsername"]);
        foreach (var invalidSql in new[]
        {
            "Server=test;Integrated Security=true;", "Server=test;Initial Catalog=;", "Server=test;Database=\" \";",
            "Server=test;Database=Example;Enlist=false;", "Server=test;Database=Example;Pooling=false;",
            "Server=test;Database=Example;UnsupportedSetting=secret-value;", "not a connection string"
        })
        {
            Environment.SetEnvironmentVariable("FintechSqlConnectionString", invalidSql);
            Throws<InvalidOperationException>(() => EtlSettings.Load());
        }
        Environment.SetEnvironmentVariable("FintechSqlConnectionString", "");
        Throws<InvalidOperationException>(() => EtlSettings.Load());
        Environment.SetEnvironmentVariable("EtlDryRun", "true");
        settings = EtlSettings.Load();
        Check(settings.SqlConnectionString == "" && settings.SqlDatabase == "", "SQL-free dry run no longer works.");
    }
    finally { foreach (var item in saved) Environment.SetEnvironmentVariable(item.Key, item.Value); }
});
Test("Site input and output live under Unprocessed", _ =>
{
    Check(SftpLayout.Input("111111") == "/Unprocessed/111111/input", "Input points to the old root layout.");
    Check(SftpLayout.Output("111111") == "/Unprocessed/111111/output", "Output is not a sibling of input.");
    Check(SftpLayout.Input("123") == "/Unprocessed/123/input", "Variable-length site IDs were lost.");
    Check(!SftpLayout.IsSiteId("Processed") && !SftpLayout.IsSiteId("output") && !SftpLayout.IsSiteId("0"), "Non-site folder accepted for scanning.");
    Throws<ArgumentException>(() => SftpLayout.Input("../111111"));
    Throws<ArgumentException>(() => SftpLayout.Output("2147483648"));
});
Test("Moved site checkpoints retain their prior input identity", _ =>
{
    Check(SftpLayout.PreviousInputDirectory("/Unprocessed/111111/input") == "/111111/input", "Previous archive key not retained.");
    Check(SftpLayout.PreviousInputDirectory("/Unprocessed/111111/input/a.zip!/nested") == "/111111/input/a.zip!/nested", "Previous child checkpoint key not retained.");
    Check(SftpLayout.PreviousInputDirectory("/Unprocessed/111111/output") == "/Unprocessed/111111/output", "Output was incorrectly aliased to an input key.");
    Check(SftpLayout.PreviousInputDirectory("/notconfigured/111111") == "/notconfigured/111111", "Exception/archive identity changed.");
});
Test("Successful archives use Processed while error folders stay at root", root =>
{
    var archive = Make(root, ".tgz", ("TIN.csv", "data"));
    var result = new FtpConnectivity(log, new FakeBackend()).ProcessArchive(archive, SftpLayout.Input("600005") + "/test.tgz", "600005", _ => { });
    Check(result.Outputs.Single().Folder == "Processed", "Success still targets ProcessedFile.");
    Check(SftpLayout.ArchiveFolders.SequenceEqual(new[] { "Processed", "ExceptionFile", "invalidFile", "notconfigured", "RegeneratedFile", "FutureDatedFiles" }), "Archive folder layout changed unexpectedly.");
});
Test("Provisioning derives the numeric site and prefixed SFTP username from username", _ =>
{
    foreach (var site in new[] { "1", "123", "600003", "2147483647", "0123", "000001", "007001", "0002147483647" })
    {
        var request = SftpUserRequest.Parse("{\"username\":\"" + site + "\"}");
        Check(request.SiteId == site && request.SftpUsername == "user" + site, "Site or SFTP username was not derived correctly.");
    }
    Check(SftpUserRequest.Parse("{\"UserName\":\"111111\"}").SiteId == "111111", "Case-insensitive field rejected.");
    foreach (var body in new[] { "{}", "[]", "null", "{", "{\"username\":\"../12\"}",
        "{\"username\":\"000000\"}", "{\"username\":\"1.2\"}", "{\"username\":\"0\"}",
        "{\"username\":\"0002147483648\"}", "{\"username\":\"+007001\"}",
        "{\"username\":\"2147483648\"}", "{\"username\":\"Admin\"}", "{\"username\":\"a/b\"}",
        "{\"username\":\"user123\"}", "{\"username\":\"123\",\"homeDirectory\":\"/\"}",
        "{\"username\":\"123\",\"siteId\":\"456\"}", "{\"username\":\"123\",\"USERNAME\":\"456\"}",
        "{\"username\":null}", "{\"username\":123}", "{\"username\":\"\"}", "{\"username\":\"-1\"}",
        "{\"username\":\" 123\"}", "{\"username\":\"123 \"}", "{\"username\":\"١٢٣\"}" })
        Throws<ProvisioningException>(() => SftpUserRequest.Parse(body));
});
Test("Provisioning detects prior layout site assignments without prefix collisions", _ =>
{
    Check(AzureLocalSftpUsers.ContainsSite("sftp-data/123/input", "sftp-data/123"), "Prior home missed.");
    Check(AzureLocalSftpUsers.ContainsSite("sftp-data/Unprocessed/123", "sftp-data/Unprocessed/123"), "New home missed.");
    Check(!AzureLocalSftpUsers.ContainsSite("sftp-data/1234", "sftp-data/123"), "Different site rejected.");
});
Test("Provisioning creates ACL folders before enabling password and verifies access", _ =>
{
    var fake = new FakeProvisioning();
    var result = fake.Service.Create(new("123"), default).GetAwaiter().GetResult();
    Check(result.HomeDirectory == "sftp-data/Unprocessed/123" && result.LoginUsername == "account.user123" && result.Password == "test-password", "Response contract wrong.");
    Check(result.SiteId == "123" && result.Username == "user123", "Returned site/login identity wrong.");
    Check(fake.Calls.SequenceEqual(new[] { "lock", "exists", "assigned", "validate", "lease", "create", "lease", "folders", "lease", "password", "verify", "lease" }), "Provisioning order changed.");
    Check(!fake.Deleted && !fake.RolledBack && fake.Disposed, "Successful provisioning rolled back or leaked resources.");
});
foreach (var rejection in new[] { "exists", "assigned", "validate" })
    Test("Provisioning conflict is read only: " + rejection, _ =>
    {
        var fake = new FakeProvisioning { Fail = rejection };
        Throws<ProvisioningException>(() => fake.Service.Create(new("123"), default).GetAwaiter().GetResult());
        Check(!fake.Calls.Contains("create") && !fake.Deleted && !fake.RolledBack, "A conflict changed an existing user/site.");
    });
foreach (var failure in new[] { "folders", "password", "verify", "invalid-id" })
    Test("Provisioning removes its new user on failure: " + failure, _ =>
    {
        var fake = new FakeProvisioning { Fail = failure };
        Throws<ProvisioningException>(() => fake.Service.Create(new("123"), default).GetAwaiter().GetResult());
        Check(fake.Deleted && fake.RolledBack, "Incomplete provisioning was left active.");
        Check(fake.Calls.IndexOf("disable") < fake.Calls.IndexOf("rollback") && fake.Calls.IndexOf("rollback") < fake.Calls.IndexOf("delete"), "Cleanup did not revoke authentication before folder/user deletion.");
    });
Test("Provisioning requires distributed lock and refuses to overwrite existing users", _ =>
{
    var fake = new FakeProvisioning { Fail = "lock" };
    Throws<ProvisioningException>(() => fake.Service.Create(new("123"), default).GetAwaiter().GetResult());
    Check(!fake.Calls.Contains("exists") && !fake.Calls.Contains("create"), "Provisioning ran without a lock.");
});
Test("Provisioning cleanup failure is explicit and does not delete folders after uncertain credential revocation", _ =>
{
    var fake = new FakeProvisioning { Fail = "verify", FailCleanup = true };
    try { fake.Service.Create(new("123"), default).GetAwaiter().GetResult(); throw new Exception("Failure expected."); }
    catch (ProvisioningException e) { Check(e.Code == "ProvisioningCleanupFailed", "Manual cleanup requirement hidden."); }
    Check(!fake.RolledBack, "Folders were deleted while login revocation was uncertain.");
});
foreach (var error in new[] { "none", "exists", "verify", "malformed", "oversized", "password", "old-contract" })
    Test("HTTP provisioning response: " + error, _ =>
    {
        var fake = new FakeProvisioning { Fail = error };
        var function = new CreateSftpUser(NullLogger<CreateSftpUser>.Instance, () => fake.Service);
        var body = error switch
        {
            "malformed" => "{",
            "oversized" => new string('x', 4097),
            "password" => "{\"username\":\"123\",\"password\":\"must-not-be-echoed\"}",
            "old-contract" => "{\"siteId\":123,\"username\":\"user123\"}",
            _ => "{\"username\":\"123\"}"
        };
        var response = function.Run(new TestHttpRequest(body), default).GetAwaiter().GetResult();
        response.Body.Position = 0;
        using var json = JsonDocument.Parse(response.Body);
        Check(response.Headers.GetValues("Cache-Control").Single() == "no-store", "Password response can be cached.");
        var result = json.RootElement;
        if (error == "none")
        {
            Check((int)response.StatusCode == 201 && result.GetProperty("success").GetBoolean(), "Successful response status wrong.");
            Check(result.GetProperty("password").GetString() == "test-password" && result.GetProperty("loginUsername").GetString() == "account.user123", "Login credentials missing.");
            Check(result.GetProperty("siteId").GetString() == "123" && result.GetProperty("username").GetString() == "user123" && result.GetProperty("error").ValueKind == JsonValueKind.Null, "Success identity/error contract wrong.");
        }
        else
        {
            var expected = error is "malformed" or "password" or "old-contract" ? 400 : error is "oversized" ? 413 : 409;
            Check((int)response.StatusCode == expected && !result.GetProperty("success").GetBoolean(), "Error HTTP status/success flag wrong.");
            Check(result.GetProperty("password").ValueKind == JsonValueKind.Null && result.GetProperty("error").GetProperty("code").GetString() != null, "Failure leaks a password or omits error details.");
            if (error == "password")
            {
                Check(result.GetProperty("error").GetProperty("code").GetString() == "CustomPasswordNotSupported", "Caller was not told that their password cannot be applied.");
                Check(fake.Calls.Count == 0 && !result.GetRawText().Contains("must-not-be-echoed"), "A supplied password caused provisioning or was echoed.");
            }
        }
    });
Test("HTTP provisioning unexpected errors return false without exposing exception contents", _ =>
{
    var function = new CreateSftpUser(NullLogger<CreateSftpUser>.Instance,
        () => throw new InvalidOperationException("secret-exception-content"));
    var response = function.Run(new TestHttpRequest("{\"username\":\"123\"}"), default).GetAwaiter().GetResult();
    response.Body.Position = 0;
    using var json = JsonDocument.Parse(response.Body);
    var result = json.RootElement;
    Check((int)response.StatusCode == 500 && !result.GetProperty("success").GetBoolean(), "Unexpected error was reported as success.");
    Check(result.GetProperty("error").GetProperty("code").GetString() == "ProvisioningFailed"
        && result.GetProperty("password").ValueKind == JsonValueKind.Null
        && !result.GetRawText().Contains("secret-exception-content"), "Exception details exposed secrets or omitted the error code.");
});
foreach (var site in new[] { "007001", "000001" })
    Test("HTTP provisioning preserves leading zeros through user and folder operations: " + site, _ =>
    {
        var fake = new FakeProvisioning { Site = site };
        var function = new CreateSftpUser(NullLogger<CreateSftpUser>.Instance, () => fake.Service);
        var response = function.Run(new TestHttpRequest("{\"username\":\"" + site + "\"}"), default).GetAwaiter().GetResult();
        response.Body.Position = 0;
        using var json = JsonDocument.Parse(response.Body);
        var result = json.RootElement;
        Check((int)response.StatusCode == 201 && result.GetProperty("success").GetBoolean(), "Leading-zero site was rejected.");
        Check(result.GetProperty("siteId").GetString() == site, "Response removed leading zeros from the site ID.");
        Check(result.GetProperty("username").GetString() == "user" + site
            && result.GetProperty("loginUsername").GetString() == "account.user" + site, "SFTP username removed leading zeros.");
        Check(result.GetProperty("homeDirectory").GetString() == "sftp-data/Unprocessed/" + site
            && SftpLayout.Input(site) == "/Unprocessed/" + site + "/input"
            && SftpLayout.Output(site) == "/Unprocessed/" + site + "/output", "Site folder path removed leading zeros.");
        Check(result.GetProperty("password").GetString() == "test-password"
            && response.Headers.GetValues("Cache-Control").Single() == "no-store", "Password response contract changed.");
        Check(fake.Calls.Contains("verify") && !fake.Deleted && !fake.RolledBack, "Provisioning did not complete access verification.");
    });
Test("HTTP leading-zero duplicate user still returns a read-only conflict", _ =>
{
    var fake = new FakeProvisioning { Site = "007001", Fail = "exists" };
    var function = new CreateSftpUser(NullLogger<CreateSftpUser>.Instance, () => fake.Service);
    var response = function.Run(new TestHttpRequest("{\"username\":\"007001\"}"), default).GetAwaiter().GetResult();
    response.Body.Position = 0;
    using var json = JsonDocument.Parse(response.Body);
    Check((int)response.StatusCode == 409
        && json.RootElement.GetProperty("error").GetProperty("code").GetString() == "UserAlreadyExists", "Leading-zero duplicate lost its conflict response.");
    Check(!fake.Calls.Contains("create") && !fake.Deleted && !fake.RolledBack, "Duplicate request changed the existing account.");
});
foreach (var extension in new[] { ".zip", ".tgz", ".tar.gz" })
    Test($"{extension}: only archive audit rows, parent ID retained by data", root =>
    {
        var archive = Make(root, extension, ("PSL.csv", "data"), ("TIN.csv", "data"), ("CON-600005.csv", "config"));
        var backend = new FakeBackend();
        new FtpConnectivity(log, backend).ProcessArchive(archive, "/Unprocessed/600005/input/" + Path.GetFileName(archive), "600005", _ => { });
        Check(backend.RecordTypes.SequenceEqual(new[] { extension.TrimStart('.').ToUpperInvariant() }), "CSV/checkpoint audit rows were created.");
        Check(backend.DataIds.All(id => id == 1) && backend.DataIds.Count == 2, "Data lost its parent archive ID.");
        Check(backend.Checkpoints.Count == 3 && backend.Checkpoints.Values.All(s => s == "Processed"), "Separate CSV checkpoints missing.");
    });
Test("Checkpoint failure rolls back CSV data and retries without CSV audit rows", root =>
{
    var archive = Make(root, ".zip", ("PSL.csv", "data"));
    var backend = new FakeBackend { FailCheckpoint = true };
    var processor = new FtpConnectivity(log, backend);
    Throws<RetryableEtlException>(() => processor.ProcessArchive(archive, "/input/checkpoint.zip", "600005", _ => { }));
    Check(backend.Committed == 0 && backend.RolledBack == 1 && backend.Checkpoints.Count == 0, "Checkpoint failure committed data/progress.");
    var retryRoot = Path.Combine(root, "retry"); Directory.CreateDirectory(retryRoot);
    var retry = Path.Combine(retryRoot, Path.GetFileName(archive)); File.Copy(archive, retry);
    backend.FailCheckpoint = false;
    processor.ProcessArchive(retry, "/input/checkpoint.zip", "600005", _ => { });
    Check(backend.Committed == 1 && backend.RecordTypes.All(t => t == "ZIP"), "Retry did not commit once using only archive audit rows.");
});
Test("Path-only history cannot suppress current CSV payloads", root =>
{
    var archive = Make(root, ".zip", ("PSL.csv", "data"), ("TIN.csv", "data"));
    var backend = new FakeBackend();
    backend.SeedLegacyCheckpoint("/input/legacy.zip!/PSL.csv", "Processed");
    new FtpConnectivity(log, backend).ProcessArchive(archive, "/input/legacy.zip", "600005", _ => { });
    Check(backend.Calls.Count == 2, "Path-only legacy history suppressed an unverified current payload.");
    Check(backend.RecordTypes.SequenceEqual(new[] { "ZIP" }), "Historical replay created CSV audit rows.");
});
Test("Regeneration progress uses separate checkpoints", root =>
{
    var archive = Make(root, ".tgz", ("PSL.csv", "regenerated\ndata"));
    var backend = new FakeBackend();
    new FtpConnectivity(log, backend).ProcessArchive(archive, "/input/regen.tgz", "600005", _ => { });
    Check(backend.RecordTypes.SequenceEqual(new[] { "TGZ" }) && backend.Checkpoints["/input/regen.tgz!/hourly-regeneration"] == "Processed", "Regeneration created a synthetic archive audit row.");
});
Test("Historical partial archive retries CSVs without verified content checkpoints", root =>
{
    var archive = Make(root, ".zip", ("PSL.csv", "data"), ("TIN.csv", "bad"));
    var backend = new FakeBackend();
    backend.SeedLegacyCheckpoint("/input/partial.zip", "Partial");
    backend.SeedLegacyCheckpoint("/input/partial.zip!/PSL.csv", "Processed");
    backend.SeedLegacyCheckpoint("/input/partial.zip!/TIN.csv", "Failed");
    var result = new FtpConnectivity(log, backend).ProcessArchive(archive, "/input/partial.zip", "600005", _ => { });
    Check(result.Result == EtlResult.Processed && backend.Calls.Count == 2 && backend.Checkpoints.Count == 2, "Historical failure blocked the recovery attempt.");
    Check(backend.RecordTypes.SequenceEqual(new[] { "ZIP" }) && result.Outputs.Single().Folder == "Processed", "Recovered archive routing is wrong.");
});
Test("Standalone MagLink CSV uses checkpoints without archive audit rows", root =>
{
    var file = Path.Combine(root, "stockLevels.csv"); File.WriteAllText(file, "data");
    var backend = new FakeBackend(); var processor = new FtpConnectivity(log, backend);
    processor.ProcessMagLink(file, "/MagLink/600005/stockLevels.csv", "600005");
    processor.ProcessMagLink(file, "/MagLink/600005/stockLevels.csv", "600005");
    Check(backend.RecordTypes.Count == 0 && backend.Calls.Count == 1 && backend.DataIds.Single() == null, "Standalone CSV audit row created or replay duplicated data.");
});
Test("Archive audit DAL rejects CSV and synthetic checkpoint identities", _ =>
{
    Throws<InvalidOperationException>(() => DAL.ValidateArchiveRecord("a.csv", "CSV", "/input/a.csv"));
    Throws<InvalidOperationException>(() => DAL.ValidateArchiveRecord("a.zip", "CSV", "/input/a.zip"));
    Throws<InvalidOperationException>(() => DAL.ValidateArchiveRecord("a.zip", "Regeneration", "/input/a.zip!/hourly-regeneration"));
    Throws<InvalidOperationException>(() => DAL.ValidateArchiveRecord("a.zip", "ZIP", "/input/a.zip!/a.csv"));
    foreach (var extension in new[] { ".zip", ".tgz", ".tar.gz" })
        DAL.ValidateArchiveRecord("a" + extension, extension.TrimStart('.').ToUpperInvariant(), "/input/a" + extension);
});
Test("Checkpoint identities preserve site zeros and previous input layout", _ =>
{
    var key = "/Unprocessed/007001/input/a.tgz!/nested/PSL.csv";
    Check(SqlFileCheckpoints.CanonicalKey(key) == SqlFileCheckpoints.CanonicalKey("\\007001\\input\\a.tgz!\\nested\\PSL.csv"), "Checkpoint path compatibility failed.");
    Check(SqlFileCheckpoints.CanonicalKey(key) != SqlFileCheckpoints.CanonicalKey(key.Replace("007001", "7001")), "Padded sites share a checkpoint.");
    Throws<InvalidDataException>(() => SqlFileCheckpoints.CanonicalKey(new string('a', 1281)));
    Check(typeof(SqlFileCheckpoints).Assembly.GetManifestResourceNames().Contains("FintechEtl.FunctionApp.deployment.Create-EtlFileCheckpoints.sql"), "Checkpoint schema is not embedded in the deployment.");
});
foreach (var extension in new[] { ".zip", ".tgz", ".tar.gz" })
{
    Test($"{extension}: same-name exception replay adds missing PSL after archive was Processed", root =>
    {
        var backend = new FakeBackend(); var processor = new FtpConnectivity(log, backend);
        var remote = "/Unprocessed/600005/input/60000520261019120000" + extension;
        var original = Make(Path.Combine(root, "original"), extension, ("TIN.csv", "tank data"));
        processor.ProcessArchive(original, remote, "600005", _ => { });
        Check(backend.Status(remote) == "Processed", "First archive did not finish.");
        var replay = Make(Path.Combine(root, "exception-replay"), extension, ("PSL.csv", "missing transactions"));
        var result = processor.ProcessArchive(replay, remote, "600005", _ => { });
        Check(result.Result == EtlResult.Processed && backend.Calls.Count == 2 && backend.Calls.Last().EndsWith("PSL.csv"), "Processed archive name suppressed a new PSL.");
        Check(backend.DataIds.All(id => id == 1), "Replay lost the original parent ProcessedFileID.");
        var identical = Make(Path.Combine(root, "identical"), extension, ("PSL.csv", "missing transactions"));
        processor.ProcessArchive(identical, remote, "600005", _ => { });
        Check(backend.Calls.Count == 2, "Identical committed PSL was processed twice.");
        var changed = Make(Path.Combine(root, "changed"), extension, ("PSL.csv", "missing transactions plus new rows"));
        processor.ProcessArchive(changed, remote, "600005", _ => { });
        Check(backend.Calls.Count == 3, "A previously successful CSV name suppressed different content.");
    });
    Test($"{extension}: partial split keeps failed PSL retryable with the same filename", root =>
    {
        var backend = new FakeBackend { Fail = "PSL.csv" }; var processor = new FtpConnectivity(log, backend);
        var remote = "/Unprocessed/600005/input/60000520261019120000" + extension;
        var original = Make(root, extension, ("PSL.csv", "transactions"), ("TIN.csv", "tank data"));
        var partial = processor.ProcessArchive(original, remote, "600005", _ => { });
        Check(partial.Result == EtlResult.Partial && backend.Status(remote) == "Partial", "Mixed CSV outcomes lost Partial status.");
        var good = ArchiveFiles.Extract(partial.Outputs.Single(o => o.Folder == "Processed").LocalPath, Path.Combine(root, "good"));
        var failedOutput = partial.Outputs.Single(o => o.Folder == "ExceptionFile");
        var bad = ArchiveFiles.Extract(failedOutput.LocalPath, Path.Combine(root, "bad"));
        Check(good.Length == 1 && Path.GetFileName(good[0]) == "TIN.csv" && bad.Length == 1 && Path.GetFileName(bad[0]) == "PSL.csv", "Partial CSV subsets were not preserved.");
        var retryDir = Path.Combine(root, "retry"); Directory.CreateDirectory(retryDir);
        var retry = Path.Combine(retryDir, Path.GetFileName(original)); File.Copy(failedOutput.LocalPath, retry);
        backend.Fail = null;
        var recovered = processor.ProcessArchive(retry, remote, "600005", _ => { });
        Check(recovered.Result == EtlResult.Processed && backend.Status(remote) == "Processed" && backend.Calls.Count == 3, "Failed PSL checkpoint blocked recovery.");
        Check(backend.Committed == 2 && backend.RolledBack == 1 && backend.DataIds.All(id => id == 1), "Recovery did not retain transactions and parent identity.");
    });
}
Test("Fully failed CSV retries after correction without requiring a new filename", root =>
{
    var backend = new FakeBackend { Fail = "PSL.csv" }; var processor = new FtpConnectivity(log, backend);
    var original = Make(root, ".tgz", ("PSL.csv", "transactions"));
    Check(processor.ProcessArchive(original, "/input/failed.tgz", "600005", _ => { }).Result == EtlResult.Failed, "Failed archive was not Failed.");
    var dir = Path.Combine(root, "retry"); Directory.CreateDirectory(dir);
    var retry = Path.Combine(dir, Path.GetFileName(original)); File.Copy(original, retry);
    backend.Fail = null;
    Check(processor.ProcessArchive(retry, "/input/failed.tgz", "600005", _ => { }).Result == EtlResult.Processed && backend.Committed == 1, "Failed archive did not recover.");
});
Test("Regeneration runs again for changed CSV content but not publication retries", root =>
{
    var backend = new FakeBackend(); var processor = new FtpConnectivity(log, backend);
    foreach (var (folder, text) in new[] { ("first", "regenerated\ntransactions"), ("retry", "regenerated\ntransactions"), ("changed", "regenerated\ntransactions plus missing rows") })
    {
        var archive = Make(Path.Combine(root, folder), ".tgz", ("PSL.csv", text));
        processor.ProcessArchive(archive, "/input/regen.tgz", "600005", _ => { });
    }
    Check(backend.RegenerationCalls == 2 && backend.Calls.Count == 2, "Regeneration checkpoint ignored a changed payload or repeated unchanged work.");
});
Test("Same-name MagLink CSV processes changed contents without CSV audit rows", root =>
{
    var file = Path.Combine(root, "stockLevels.csv"); File.WriteAllText(file, "first reading");
    var backend = new FakeBackend(); var processor = new FtpConnectivity(log, backend);
    processor.ProcessMagLink(file, "/MagLink/600005/stockLevels.csv", "600005");
    File.WriteAllText(file, "updated reading");
    processor.ProcessMagLink(file, "/MagLink/600005/stockLevels.csv", "600005");
    processor.ProcessMagLink(file, "/MagLink/600005/stockLevels.csv", "600005");
    Check(backend.Committed == 2 && backend.Calls.Count == 2 && backend.RecordTypes.Count == 0, "MagLink content versions were conflated.");
});
Test("SQL checkpoint identity distinguishes content versions without changing schema", root =>
{
    var file = Path.Combine(root, "PSL.csv"); File.WriteAllText(file, "first"); var first = ArchiveFiles.ContentHash(file);
    File.WriteAllText(file, "second"); var second = ArchiveFiles.ContentHash(file);
    byte[] Key(string path, string hash)
    {
        using var command = new System.Data.SqlClient.SqlCommand(); SqlFileCheckpoints.AddKey(command, path, hash);
        Check((string)command.Parameters["@RemoteKey"].Value == SqlFileCheckpoints.CanonicalKey(path), "Remote key lost its readable identity.");
        return (byte[])command.Parameters["@KeyHash"].Value;
    }
    var remote = "/Unprocessed/007001/input/archive.tgz!/nested/PSL.csv";
    Check(!Key(remote, first).SequenceEqual(Key(remote, second)) && !Key(remote, first).SequenceEqual(Key(remote, null)), "Different or unverified payloads share a checkpoint.");
    Check(Key(remote, first).SequenceEqual(Key(remote.Replace("/Unprocessed", "").Replace('/', '\\'), first.ToLowerInvariant())), "Content checkpoint aliases or hash case are inconsistent.");
    Throws<InvalidDataException>(() => Key(remote, "invalid"));
});
Test("A future-dated ZIP queues one detailed alert after quarantine", root =>
{
    const string site = "600005";
    const string filename = "60000520270101120000.zip";
    var original = Make(root, ".zip", ("PSL.csv", "synthetic test data"));
    var inputFile = Path.Combine(root, filename);
    File.Move(original, inputFile);
    var input = SftpLayout.Input(site) + "/" + filename;
    var destination = $"/FutureDatedFiles/{site}/{filename}";
    var quarantineFile = Path.Combine(root, SftpLayout.FutureDatedFolder, site, filename);
    var checkedAt = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
    var tolerance = TimeSpan.FromMinutes(20);
    var future = ArchiveFiles.FutureTimestamp(Path.GetFileName(inputFile), site, checkedAt, tolerance);
    Check(future.HasValue, "Sample ZIP was not detected as future-dated.");
    var digest = new AlertDigest();
    void Capture(string category, string alertSite, string file, string disposition, string detail) =>
        digest.Add(new EtlAlert(category, alertSite, file, disposition, detail, "test", checkedAt));

    Throws<IOException>(() => EtlTimer.QuarantineFutureDatedArchive(site, input, future.Value, checkedAt, tolerance,
        () => throw new IOException("Test move failed"), Capture));
    Check(digest.Total == 0 && File.Exists(inputFile), "Failed move must not report a successful quarantine.");

    EtlTimer.QuarantineFutureDatedArchive(site, input, future.Value, checkedAt, tolerance, () =>
    {
        Directory.CreateDirectory(Path.GetDirectoryName(quarantineFile)!);
        File.Move(inputFile, quarantineFile);
        return destination;
    }, Capture);
    Check(!File.Exists(inputFile) && File.Exists(quarantineFile) && digest.Total == 1, "Expected one alert after the ZIP moved.");
    var email = EtlErrorEmails.Render(digest, "test-app", false);
    Check(email.Subject.Contains("FutureDatedArchive") && email.Subject.Contains(site), "Alert subject lost the category or site.");
    foreach (var value in new[] { filename, destination, "2027-01-01 12:00:00 PKT", "2026-12-01 14:30:00 PKT", "20-minute", "2026-12-01 14:50:00 PKT" })
        Check(email.Text.Contains(value) && email.Html.Contains(value), "Alert omitted: " + value);
});
Test("Individual email keeps one event, site and file diagnostics after persistence", root =>
{
    for (var i = 0; i < 500; i++)
    {
        var item = new EtlAlert("FileRetry", "007001", "file" + i, "Input retained", "example", "run", DateTimeOffset.UtcNow);
        var saved = JsonSerializer.Deserialize<EtlAlert>(JsonSerializer.Serialize(item));
        var message = new AlertDigest(); message.Add(saved);
        var rendered = EtlErrorEmails.Render(message, "test-app", false);
        Check(message.Total == 1 && message.Samples.Count == 1 && rendered.Subject.Contains("007001") && rendered.Text.Contains("file" + i), "Individual event was merged or lost.");
    }
});
Test("Alert environment labels replace the resource name in subject and both bodies", _ =>
{
    var previous = Environment.GetEnvironmentVariable("EtlEnvironment");
    try
    {
        foreach (var (environment, label) in new[] { ("Production", "PROD"), ("Staging", "STAG"), (" production ", "PROD"), ("stag", "STAG") })
        {
            Environment.SetEnvironmentVariable("EtlEnvironment", environment);
            var digest = new AlertDigest();
            digest.Add(new("FileProcessingFailure", "007214", "archive.zip", "ExceptionFile", "Example failure", "run", DateTimeOffset.UtcNow));
            foreach (var test in new[] { true, false })
            {
                var body = EtlErrorEmails.Render(digest, "func-fintech-ETL-stag", test);
                Check(body.Subject.Contains("Fintech ETL " + label) && body.Text.Contains("Application: Fintech ETL " + label)
                    && body.Html.Contains("Fintech ETL " + label), "An email field retained the wrong environment.");
                Check(!body.Subject.Contains("func-fintech-ETL-stag") && !body.Html.Contains("func-fintech-ETL-stag"), "Resource name overrides the configured environment.");
            }
        }
        Check(EtlErrorEmails.AlertApplicationName("original-app", null) == "original-app"
            && EtlErrorEmails.AlertApplicationName("original-app", "unknown") == "original-app", "Unconfigured installations lost their existing label.");
    }
    finally { Environment.SetEnvironmentVariable("EtlEnvironment", previous); }
});
Test("Error email redacts credentials and encodes untrusted diagnostics", root =>
{
    var old = Environment.GetEnvironmentVariable("TestConnectionString");
    try
    {
        Environment.SetEnvironmentVariable("TestConnectionString", "Server=example;Password=SentinelSecret123;AccessKey=SentinelKey456;");
        var digest = new AlertDigest();
        digest.Add(new("Partial", "007001", "file", "Split", "<script>bad</script> SentinelSecret123 SentinelKey456 Password=OtherSecret789", "run", DateTimeOffset.UtcNow));
        var message = EtlErrorEmails.Render(digest, "test-app", true);
        Check(!message.Text.Contains("SentinelSecret") && !message.Text.Contains("SentinelKey") && !message.Text.Contains("OtherSecret"), "Credentials leaked into email.");
        Check(!message.Html.Contains("<script>") && message.Html.Contains("&lt;script&gt;") && message.Text.Contains("synthetic notification test"), "HTML encoding or test labeling missing.");
    }
    finally { Environment.SetEnvironmentVariable("TestConnectionString", old); }
});
Test("Partial result exposes the actual failed CSV diagnostic for alerting", root =>
{
    var archive = Make(root, ".tgz", ("PSL.csv", "bad"), ("TIN.csv", "good"));
    var backend = new FakeBackend { Fail = "PSL.csv" };
    var outcome = new FtpConnectivity(log, backend).ProcessArchive(archive, "/Unprocessed/600005/input/example.tgz", "600005", _ => { });
    Check(outcome.Result == EtlResult.Partial && outcome.Errors.Count == 1 && outcome.Errors[0].Contains("PSL.csv"), "Partial failure has no CSV-specific diagnostics.");
});
Test("Email recipients trim and deduplicate addresses", root =>
{
    var old = Environment.GetEnvironmentVariable("EMAIL_RECIPIENTS");
    try
    {
        Environment.SetEnvironmentVariable("EMAIL_RECIPIENTS", "usman.tariq@octopusdtl.com, usman.tariq@octopusdtl.com; ameer.hamza@octopusdtl.com");
        Check(EtlErrorEmails.Recipients().Length == 2, "Recipients contain duplicate or untrimmed addresses.");
        Environment.SetEnvironmentVariable("EMAIL_RECIPIENTS", "invalid address");
        Throws<System.FormatException>(() => EtlErrorEmails.Recipients());
    }
    finally { Environment.SetEnvironmentVariable("EMAIL_RECIPIENTS", old); }
});
Test("Notconfigured alert depends on destination folder existence, including empty folders", root =>
{
    Check(EtlTimer.ShouldAlertNotConfigured(["notconfigured"], _ => false), "First file into a missing site folder should notify.");
    Check(!EtlTimer.ShouldAlertNotConfigured(["notconfigured"], _ => true), "Existing site folder must suppress notification even if empty.");
    Check(!EtlTimer.ShouldAlertNotConfigured(["MagLinkNotConfigured"], _ => true), "MagLink destination should use the same suppression rule.");
});
System.Data.SqlClient.SqlException SqlFailure(int number)
{
    const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
    var errors = (System.Data.SqlClient.SqlErrorCollection)Activator.CreateInstance(typeof(System.Data.SqlClient.SqlErrorCollection), true);
    var constructor = typeof(System.Data.SqlClient.SqlError).GetConstructors(hidden).First();
    var args = constructor.GetParameters().Select(p => p.Name is "infoNumber" ? (object)number : p.ParameterType == typeof(string) ? "Synthetic SQL error" : p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
    var error = constructor.Invoke(args);
    typeof(System.Data.SqlClient.SqlErrorCollection).GetMethod("Add", hidden).Invoke(errors, [error]);
    return (System.Data.SqlClient.SqlException)typeof(System.Data.SqlClient.SqlException).GetMethod("CreateException", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic, null, [typeof(System.Data.SqlClient.SqlErrorCollection), typeof(string)], null).Invoke(null, [errors, "16.0"]);
}
Test("Transient retries do not email, permanent SQL payload failures do", root =>
{
    foreach (var number in new[] { -2, 1205, 40501, 40197, 40613, 10053, 10054 })
    {
        var error = SqlFailure(number);
        Check(FtpConnectivity.IsRetryable(error) && !EtlFailurePolicy.ShouldEmail(error), "Transient SQL failure would send an email or be routed to exception.");
    }
    foreach (var number in new[] { 2628, 8152, 245, 8115, 515, 547 })
    {
        var error = SqlFailure(number);
        Check(!FtpConnectivity.IsRetryable(error) && EtlFailurePolicy.ShouldEmail(error), "Permanent SQL data failure would retry indefinitely or lack an email.");
    }
    Check(!EtlFailurePolicy.ShouldEmail(new IOException("Temporary transport")) && !EtlFailurePolicy.ShouldEmail(new RetryableEtlException("Retry later")), "Routine retry would email.");
    Check(EtlFailurePolicy.ShouldEmail(new UnauthorizedAccessException("Access denied")), "Permission failure was hidden.");
});
Test("Mixed archive SQL truncation commits good CSV and routes failed CSV to Partial exception output", root =>
{
    var archive = Make(root, ".tgz", ("PSL.csv", "valid sales"), ("PPD.csv", "oversized payment"));
    var backend = new FakeBackend { Fail = "PPD.csv", Failure = SqlFailure(2628) };
    var result = new FtpConnectivity(log, backend).ProcessArchive(archive, "/Unprocessed/600005/input/mixed.tgz", "600005", _ => { });
    Check(result.Result == EtlResult.Partial && backend.Committed == 1 && backend.RolledBack == 1 && backend.Status("/Unprocessed/600005/input/mixed.tgz") == "Partial", "Permanent PPD failure lost the successful CSV or left the archive in endless Retry.");
    var failed = ArchiveFiles.Extract(result.Outputs.Single(o => o.Folder == "ExceptionFile").LocalPath, Path.Combine(root, "failed"));
    Check(failed.Length == 1 && Path.GetFileName(failed[0]) == "PPD.csv", "Wrong CSVs were placed into the exception subset.");
});
Test("Transient SQL failure retains archive and recovers on the next attempt", root =>
{
    var archive = Make(root, ".zip", ("PSL.csv", "sales"));
    var backend = new FakeBackend { Fail = "PSL.csv", Failure = SqlFailure(1205) }; var processor = new FtpConnectivity(log, backend);
    Throws<System.Data.SqlClient.SqlException>(() => processor.ProcessArchive(archive, "/input/temporary.zip", "600005", _ => { }));
    Check(backend.Status("/input/temporary.zip") == "Retry" && backend.Committed == 0, "Transient failure was terminal or committed incomplete CSV data.");
    backend.Fail = null;
    var retryDirectory = Path.Combine(root, "retry-after-timeout"); Directory.CreateDirectory(retryDirectory);
    var retryArchive = Path.Combine(retryDirectory, Path.GetFileName(archive)); File.Copy(archive, retryArchive);
    Check(processor.ProcessArchive(retryArchive, "/input/temporary.zip", "600005", _ => { }).Result == EtlResult.Processed && backend.Committed == 1, "Transient failure did not recover normally.");
});
Test("SFTP publication reconnects after SQL commit without repeating CSV writes", root =>
{
    var archive=Make(root,".zip",("PSL.csv","data"));var backend=new FakeBackend();
    var outcome=new FtpConnectivity(log,backend).ProcessArchive(archive,"/Unprocessed/600005/input/test.zip","600005",_=>{});
    var sqlCalls=backend.Calls.Count;bool connected=true,ready=false,moved=false;int probes=0;
    SftpSessionRecovery.EnsureReady(()=>connected,()=>{connected=true;ready=true;},
        ()=>{if(++probes==1)throw SftpRecoveryChecks.Closed();},()=>connected=false,delay:_=>{});
    ArchivePublisher.Publish(outcome,archive,_=>throw new Exception("Unexpected copy."),
        _=>{Check(ready,"Moved before restoring SFTP.");moved=true;},()=>throw new Exception("Unexpected delete."));
    Check(moved && backend.Calls.Count==sqlCalls && backend.Committed==1,"Connection recovery replayed committed CSV work.");
});
Console.WriteLine($"{passed} regression scenarios passed. No SQL/SFTP connections or live writes were made.");

sealed class FakeBackend : IEtlBackend
{
    readonly Dictionary<string, int> ids = new();
    readonly Dictionary<int, string> statuses = new();
    readonly Dictionary<string, string> contentStatuses = new();
    public List<string> Calls { get; } = [];
    public List<string> RecordTypes { get; } = [];
    public List<int?> DataIds { get; } = [];
    public Dictionary<string, string> Checkpoints { get; } = new();
    public bool FailCheckpoint { get; set; }
    public bool Configured { get; set; } = true;
    public string Fail { get; set; }
    public Exception Failure { get; set; }
    public bool FailRegeneration { get; set; }
    public DateTime? Regeneration { get; private set; }
    public int RegenerationCalls { get; private set; }
    public int Committed { get; private set; }
    public int RolledBack { get; private set; }
    public bool IsConfigured(string site) => Configured;
    public string Status(string key) => ids.TryGetValue(key, out var id) ? statuses.GetValueOrDefault(id) : null;
    public int EnsureRecord(string local, string type, string key)
    {
        RecordTypes.Add(type);
        if (!ids.TryGetValue(key, out var id)) ids[key] = id = ids.Count + 1;
        return id;
    }
    public void SetStatus(int id, string status, string error = null) => statuses[id] = status;
    public string CheckpointStatus(string key, string contentHash) => contentStatuses.GetValueOrDefault(key + "|" + contentHash);
    public void SetCheckpoint(string key, string contentHash, string status, string error = null)
    {
        if (FailCheckpoint && status == "Processed") throw new RetryableEtlException("Test checkpoint failure.");
        void Commit() { Checkpoints[key] = status; contentStatuses[key + "|" + contentHash] = status; }
        if (Transaction.Current == null) Commit();
        else Transaction.Current.EnlistVolatile(new TestWrite(Commit, () => { }), EnlistmentOptions.None);
    }
    public void SeedLegacyCheckpoint(string key, string status)
    {
        ids[key] = ids.Count + 1;
        statuses[ids[key]] = status;
    }
    public void ValidateCsv(string file, string site) { }
    public void ProcessCsv(string file, string site, int? id)
    {
        DataIds.Add(id);
        Calls.Add(file);
        if (Transaction.Current == null) throw new Exception("CSV transaction missing.");
        Transaction.Current.EnlistVolatile(new TestWrite(() => Committed++, () => RolledBack++), EnlistmentOptions.None);
        if (Path.GetFileName(file) == Fail) throw Failure ?? new InvalidDataException("Test data error.");
        if (ArchiveFiles.HasRegeneratedMarker(file)) File.WriteAllText(file, "marker removed by reader");
    }
    public void Regenerate(string site, DateTime timestamp)
    {
        if (FailRegeneration) throw new RetryableEtlException("Test timeout.");
        RegenerationCalls++;
        Regeneration = timestamp;
    }
}

sealed class TestWrite(Action committed, Action rolledBack) : IEnlistmentNotification
{
    public void Prepare(PreparingEnlistment enlistment) => enlistment.Prepared();
    public void Commit(Enlistment enlistment) { committed(); enlistment.Done(); }
    public void Rollback(Enlistment enlistment) { rolledBack(); enlistment.Done(); }
    public void InDoubt(Enlistment enlistment) => enlistment.Done();
}

sealed class FakeConFileStore : IConFileStore
{
    public HashSet<string> Directories { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);
    public bool FailRename { get; set; }
    public bool Exists(string path) => Files.ContainsKey(path) || Directories.Contains(path);
    public void EnsureDirectory(string path) => Directories.Add(path);
    public void Upload(string localFile, string remotePath) => Files.Add(remotePath, File.ReadAllText(localFile));
    public void Rename(string source, string destination)
    {
        if (FailRename) throw new IOException("Test publication failure.");
        Files.Add(destination, Files[source]);
        Files.Remove(source);
    }
    public void Delete(string path) => Files.Remove(path);
}

sealed class FakeProvisioning : ILocalSftpUsers, ISiteSftpFolders, IProvisioningLease
{
    public string Site { get; init; } = "123";
    public string Fail { get; set; }
    public Exception Failure { get; set; }
    public bool FailCleanup { get; set; }
    public bool Deleted { get; private set; }
    public bool RolledBack { get; private set; }
    public bool Disposed { get; private set; }
    public List<string> Calls { get; } = [];
    public SftpUserProvisioner Service => new(this, () => this, () => { Step("lock"); return this; }, "account", "account.blob.core.windows.net", 22);
    void Step(string step)
    {
        Calls.Add(step);
        if (Fail == step && step is not "exists" and not "assigned") throw new ProvisioningException(409, "TestFailure", "Expected test failure.");
    }
    void CheckUsername(string username)
    {
        if (username != "user" + Site) throw new InvalidOperationException("SFTP operation used an unprefixed or incorrect username.");
    }
    void CheckSite(string site)
    {
        if (site != Site) throw new InvalidOperationException("Folder operation used a prefixed or incorrect site ID.");
    }
    public Task<bool> Exists(string username, CancellationToken cancellation) { CheckUsername(username); Step("exists"); return Task.FromResult(Fail == "exists"); }
    public Task<bool> IsSiteAssigned(string site, CancellationToken cancellation) { CheckSite(site); Step("assigned"); return Task.FromResult(Fail == "assigned"); }
    public Task<LocalSftpUser> Create(string username, string home, CancellationToken cancellation)
    {
        CheckUsername(username);
        if (home != "sftp-data/Unprocessed/" + Site) throw new InvalidOperationException("Incorrect home directory.");
        Step("create"); return Task.FromResult(new LocalSftpUser(username, home, Fail == "invalid-id" ? 0 : 2345));
    }
    public Task<string> EnablePassword(LocalSftpUser user, CancellationToken cancellation) { CheckUsername(user.Name); Step("password"); return Task.FromResult("test-password"); }
    public Task Disable(string username, CancellationToken cancellation)
    {
        CheckUsername(username); Step("disable"); if (FailCleanup) throw new IOException("Test cleanup error."); return Task.CompletedTask;
    }
    public Task Delete(string username, CancellationToken cancellation) { CheckUsername(username); Step("delete"); Deleted = true; return Task.CompletedTask; }
    public void ValidateNewSite(string site) { CheckSite(site); Step("validate"); }
    public void Create(string site, int ownerId) { CheckSite(site); Step("folders"); }
    public void Verify(string site, string username, string password) { CheckSite(site); CheckUsername(username); Step("verify"); }
    public void Rollback() { Step("rollback"); RolledBack = true; }
    void IProvisioningLease.Verify() => Step("lease");
    public void Dispose() => Disposed = true;
}
