using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using WinUninstaller.Models;
using WinUninstaller.Services;
using WinUninstaller.ViewModels;

internal static class Regression109
{
    private sealed class ReportedLengthStream(byte[] data, long reported) : MemoryStream(data)
    {
        public override long Length => reported;
    }

    private static int _passed;
    private static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
        Console.WriteLine("PASS " + name);
        _passed++;
    }
    private static async Task Throws<T>(Func<Task> action, string name) where T : Exception
    {
        try { await action(); }
        catch (T) { Check(true, name); return; }
        throw new InvalidOperationException(name);
    }
    internal static async Task<int> RunAsync()
    {
        using var memory = new SqliteConnection($"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False");
        memory.Open();
        var db = new DatabaseService(memory);
        ReviewAndLifetime(db);
        await CheckpointsAsync();
        await FilesAsync();
        await HistoryAsync(db);
        await ConcurrentDatabaseAsync(db);
        Receipts();
        Console.WriteLine($"RESULT {_passed} passed");
        return 0;
    }

    private static void ReviewAndLifetime(DatabaseService db)
    {
        // No journal or icon files are opened by constructing the desktop model.
        using var vm = new AppListViewModel(new(), new(new()), db, new(), new());
        var apps = new[] { new InstalledApp { Id = "a", Name = "A" }, new InstalledApp { Id = "b", Name = "B" } };
        var owned = new ResidualItem { CanClean = true, Path = "owned" };
        var shared = new ResidualItem { CanClean = false, Path = "shared" };
        var good = new ResidualScanResult(ResidualScanState.CompletedWithFindings, [owned, shared]);
        var failed = new ResidualScanResult(ResidualScanState.Failed, [], "access denied");
        vm.PublishScannedGroups(apps, [new(apps[0], 1, good, 0, [owned, shared]), new(apps[1], 2, failed, 2, [])]);
        var id = vm.ResidualReviewId!;
        Check(vm.IsGroupedResidualReview && vm.IsResidualOpen && vm.NativeResidualGroups.Select(group => group.Name).SequenceEqual(["A", "B"]),
            "M14 both owners are visible, including an empty failed group");
        vm.LanguageCode = "ar";
        Check(vm.NativeResidualGroups.Last().Status == failed.Message("ar") && vm.NativeResidualGroups.Last().Error == "access denied",
            "M14 localized per-app scan state preserves the failure reason");
        Check(!owned.IsSelected && !shared.IsSelected, "M14 review starts with no selected items");
        var before = vm.ResidualSelectionVersion;
        vm.SelectAllResiduals();
        Check(owned.IsSelected && !shared.IsSelected && vm.ResidualSelectionVersion != before, "M14 only eligible items are selected");
        try { vm.RequireCurrentResidualReview(id, before, true); throw new Exception("Stale selection accepted"); }
        catch (InvalidDataException) { Check(true,"M14 stale confirmation refused"); }
        vm.RequireCurrentResidualReview(id, vm.ResidualSelectionVersion, true);
        vm.SkipResidualCleanup();
        Check(!vm.IsResidualOpen && vm.ResidualReviewId is null, "M14 skip closes the review without IO");
        vm.OpenQueueResidualReview();
        Check(vm.ResidualReviewId != id && !owned.IsSelected, "M14 reopened review resets confirmation and selection");
        vm.Dispose();
        var version = vm.ResidualSelectionVersion;
        owned.IsSelected = true;
        Check(vm.ResidualSelectionVersion == version, "M23 disposed view model detached item observer");
        vm.Dispose();
        Check(vm.LoadAppsAsync().IsCompletedSuccessfully, "M23 disposed model rejects inventory work and can be disposed twice");
        var sorted = AppListViewModel.QueryApps([new() { Name = "B", Publisher = null!, Version = null! }, apps[0]],
            AppCategory.All, SortMode.NameAsc, "a");
        Check(sorted.Count == 1 && sorted[0] == apps[0], "search tolerates absent metadata and keeps ordering");
    }

    private static async Task CheckpointsAsync()
    {
        static QueueJournalSnapshot Snapshot(string id) => new(id, DateTimeOffset.UtcNow, true, false, []);
        var unavailable = QueueJournal.UnavailableRecovery(new IOException("busy writer"));
        Check(QueueJournal.NeedsReview(unavailable) && unavailable.Reviews!.Single().Evidence.Contains("busy writer"),
            "M29 unavailable lease blocks admission and preserves cause without writing recovery over the owner");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var sequence = new List<string>();
        var writer = new QueueCheckpointWriter(snapshot =>
        {
            if (snapshot.QueueId == "initial") { entered.SetResult(); if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException(); }
            sequence.Add(snapshot.QueueId);
        });
        var initial = writer.WriteAsync(Snapshot("initial"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var preparation = writer.WriteAsync(Snapshot("prepared"));
        var launched = false;
        var launch = QueueCheckpointWriter.AfterCheckpointAsync(preparation, () => Task.FromResult(launched = true), default);
        Check(!initial.IsCompleted && !preparation.IsCompleted && !launched, "M29 slow storage yields to caller and holds launch");
        release.Set();
        await launch.WaitAsync(TimeSpan.FromSeconds(2));
        await writer.WriteAsync(Snapshot("terminal"));
        Check(sequence.SequenceEqual(["initial","prepared","terminal"]) && launched, "M29 durable prepare precedes launch and terminal state");
        var writes = 0;
        var broken = new QueueCheckpointWriter(_ => { writes++; throw new IOException("disk full"); });
        var bad = broken.WriteAsync(Snapshot("prepare"));
        await Throws<IOException>(() => QueueCheckpointWriter.AfterCheckpointAsync<int>(bad, () => throw new Exception("launch ran"), default),
            "M29 failed prepare never launches");
        await Throws<IOException>(() => broken.WriteAsync(Snapshot("later")), "M29 write failure blocks later checkpoints");
        Check(writes == 1, "M29 terminal state cannot overwrite failed checkpoint");
        await Throws<OperationCanceledException>(() => QueueCheckpointWriter.AfterCheckpointAsync<int>(Task.CompletedTask,
            () => throw new Exception("cancelled launch ran"), new CancellationToken(true)), "M29 cancellation between save and launch is honored");
    }

    private static async Task FilesAsync()
    {
        Check(InstallationJournal.InterpretAttributes(uint.MaxValue, 2, "a") is null &&
              InstallationJournal.InterpretAttributes(uint.MaxValue, 3, "a") is null, "M27 missing file and missing parent are normal absences");
        await Throws<UnauthorizedAccessException>(() => Task.FromResult(InstallationJournal.InterpretAttributes(uint.MaxValue, 5, "private")),
            "M27 access denied stays distinguishable");
        await Throws<IOException>(() => Task.FromResult(InstallationJournal.InterpretAttributes(uint.MaxValue, 32, "busy")), "M27 sharing failure retains its cause");
        Check(InstallationJournal.InterpretAttributes((uint)FileAttributes.ReparsePoint, 0, "link") == FileAttributes.ReparsePoint, "M27 reparse information is preserved");
        var bytes = new byte[4 * 1024 * 1024];
        bytes[^1] = 18;
        using var stream = new MemoryStream(bytes);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var copy = BoundedFile.Read(stream, bytes.Length);
        var allocation = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(copy.AsSpan().SequenceEqual(bytes) && allocation < bytes.Length + 64 * 1024, "M28 four MiB uses one payload-sized allocation");
        using var grows = new ReportedLengthStream([1,2,3], 2);
        using var shrinks = new ReportedLengthStream([1,2], 3);
        using var oversized = new ReportedLengthStream([1], 10_000_000);
        await Throws<IOException>(() => Task.FromResult(BoundedFile.Read(grows, 3)), "M28 growth rejected without accepting truncated JSON");
        await Throws<EndOfStreamException>(() => Task.FromResult(BoundedFile.Read(shrinks, 3)), "M28 truncation rejected");
        await Throws<IOException>(() => Task.FromResult(BoundedFile.Read(oversized, 3)), "M28 oversize rejected before allocation");
        var data = Enumerable.Range(0, 10000).Select(i => (Index: i, Time: i % 11)).ToArray();
        Check(InstallationJournal.MostRecent(data, 27, x => x.Time, default).SequenceEqual(data.OrderByDescending(x => x.Time).Take(27)),
            "L10 bounded recent selection preserves descending order and tie order");
        await Throws<OperationCanceledException>(() => Task.FromResult(InstallationJournal.MostRecent(data, 1, x => x.Time, new CancellationToken(true))),
            "L10 cancellation interrupts log selection");
        foreach (var (width, height, expected) in new[] { (32, 32, (0,0)), (600,200,(256,0)), (48,1024,(0,256)) })
        {
            var header = new byte[24];
            new byte[] {137,80,78,71,13,10,26,10}.CopyTo(header,0);
            "IHDR"u8.CopyTo(header.AsSpan(12));
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(16),width);
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(20),height);
            using var png = new MemoryStream(header);
            Check(IconCacheService.DecodeSize(png) == expected && png.Position == 0, $"L15 native size or capped long edge for {width}x{height}");
        }
    }

    private static async Task HistoryAsync(DatabaseService db)
    {
        for (var i = 0; i < 125; ++i) db.AddRecord(new UninstallRecord { AppName = $"History {i:D3}", Outcome = "Failed" });
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        List<UninstallRecord> Read(bool include, long? before, int limit, string search)
        {
            if (search == "History 000")
            {
                started.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("reader");
            }
            if (search == "fault") throw new IOException("injected read failure");
            return db.GetHistoryPage(include, before, limit, search);
        }
        using var history = new HistoryViewModel(db, Read, true);
        history.Search = "History 000";
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(history.IsReading && history.PageNotice.Length > 0 && !history.PendingPage.IsCompleted, "M32 slow page is asynchronous with visible loading");
        history.Search = "History 124";
        release.Set();
        await history.PendingPage.WaitAsync(TimeSpan.FromSeconds(5));
        Check(history.Records.Single().Record.AppName == "History 124" && history.TotalCount == 1 && history.PageNotice == "",
            "M32 newer search wins over the slower cancelled query");
        Check(!history.CanClear && history.CanExport, "M32 filtered history can export but cannot clear all records");
        var export = history.ExportRowsAsync();
        var supportCount = history.ReadReportCountAsync(false);
        history.Search = "fault";
        Check((await export).Single().AppName == "History 124" && await supportCount == 125,
            "M32 concurrent exports preserve the captured filter and unfiltered support count");
        await history.PendingPage;
        Check(history.LoadError.Contains("injected") && history.Records.Count == 0 && !history.HasOlderPage, "M32 failure clears stale rows and exposes reason");
        Check(!history.CanExport && !history.CanClear, "M32 failed page refuses export and clear");
        history.Search = "";
        await history.PendingPage;
        Check(history.CanClear && history.CanExport, "M32 complete unfiltered page restores actions");
        var first = history.Records[0].Record.Id;
        history.OpenOlderPage();
        await history.PendingPage;
        Check(history.PageNumber == 2 && history.Records.Count == 25 && history.HasNewerPage, "M32 keyset pagination remains consistent");
        history.OpenNewerPage();
        await history.PendingPage;
        Check(history.PageNumber == 1 && history.Records[0].Record.Id == first, "M32 newer page restores its cursor");
        history.Search = "closing";
        var pending = history.PendingPage;
        history.Dispose();
        await pending;
        Check(history.Records.Count == 100 && !history.IsReading, "M23 close during pending read cancels publication");
    }

    private static async Task ConcurrentDatabaseAsync(DatabaseService db)
    {
        var operation = Guid.NewGuid().ToString("N");
        db.BeginAttempt(new() { OperationId = operation, AppId = "owned", AppName = "Concurrent attempt", Outcome = "AttemptPending" });
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writers = Enumerable.Range(0, 6).Select(async i =>
        {
            await start.Task;
            return await Task.Run(() =>
            {
                db.SetSetting("worker-" + i, "saved");
                return db.AddRecord(new() { OperationId = operation, AppId = "owned", AppName = "Concurrent attempt",
                    Outcome = "Failed", Notes = "terminal-" + i, ExitCode = 100 + i, ExitObserved = true });
            });
        }).ToArray();
        start.SetResult();
        var ids = await Task.WhenAll(writers).WaitAsync(TimeSpan.FromSeconds(15));
        var stored = db.GetHistory(search: "Concurrent attempt").Single();
        Check(ids.All(id => id == stored.Id) && stored.Outcome == "Failed" && stored.Notes == "terminal-" + (stored.ExitCode - 100),
            "SQLite concurrent completions retain one coherent terminal row");
        Check(Enumerable.Range(0, 6).All(i => db.GetSetting("worker-" + i) == "saved"),
            "SQLite concurrent connections persist every independent setting");
    }

    private static void Receipts()
    {
        var identity = new RegistryResidualIdentity("Example Tool", "Example Vendor",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Example Vendor", "Tool"),
            @"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\ExampleTool", "64-bit");
        var path = RegistryResidualPolicy.ExpectedPath(identity);
        var snapshot = new RegistryResidualSnapshot(path, 64, new() { ["InstallLocation"] = identity.InstallRoot,
            ["UninstallRegistryKey"] = identity.RegistrationPath }, 0, true);
        var evidence = new RegistryResidualEvidence(identity, snapshot, RegistryResidualKind.Key, RegistryResidualPolicy.Fingerprint(snapshot));
        var bytes = RegistryResidualPolicy.BackupReg(evidence);
        const string backup = @"C:\ReceiptOnly\example.reg";
        var receipt = new RegistryResidualCleanupService.BackupManifest(path, backup, identity.Name, DateTimeOffset.UtcNow,
            "RegistryKey", Convert.ToHexString(SHA256.HashData(bytes)), evidence);
        var json = JsonSerializer.SerializeToUtf8Bytes(receipt);
        var decoded = RegistryResidualCleanupService.ReadRestoreEvidence(json, backup);
        Check(decoded is not null && RegistryResidualCleanupService.MatchesRestoreBytes(decoded, bytes), "M36 current writer's intact receipt and matching bytes validate");
        Check(RegistryResidualCleanupService.ReadRestoreEvidence(json, backup + ".other") is null, "M36 receipt cannot select another backup");
        bytes[^1] ^= 1;
        Check(!RegistryResidualCleanupService.MatchesRestoreBytes(receipt, bytes), "M36 byte mismatch refuses restoration");
        foreach (var (label, mutate) in new (string, Action<JsonNode>)[]
        {
            ("missing evidence", n => n.AsObject().Remove("Evidence")),
            ("null snapshot", n => n["Evidence"]!["Snapshot"] = null),
            ("missing kind", n => n["Evidence"]!.AsObject().Remove("Kind")),
            ("null root", n => n["Evidence"]!["Identity"]!["InstallRoot"] = null),
            ("null dictionary value", n => n["Evidence"]!["Snapshot"]!["Values"]!["InstallLocation"] = null),
            ("different owner", n => n["AppName"] = "Other"),
            ("changed fingerprint", n => n["Evidence"]!["Fingerprint"] = "00"),
            ("missing timestamp", n => n.AsObject().Remove("CreatedUtc"))
        })
        {
            var node = JsonNode.Parse(json)!;
            mutate(node);
            bool rejected;
            try { rejected = RegistryResidualCleanupService.ReadRestoreEvidence(JsonSerializer.SerializeToUtf8Bytes(node), backup) is null; }
            catch (JsonException) { rejected = true; }
            Check(rejected, "M36 rejects " + label);
        }
        var duplicate = System.Text.Encoding.UTF8.GetBytes("{\"Kind\":\"RegistryKey\"," + System.Text.Encoding.UTF8.GetString(json)[1..]);
        try { RegistryResidualCleanupService.ReadRestoreEvidence(duplicate, backup); throw new Exception("Duplicate accepted"); }
        catch (JsonException) { Check(true, "M36 duplicate JSON members fail explicitly"); }
    }
}
