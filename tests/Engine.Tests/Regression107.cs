using Microsoft.Data.Sqlite;
using WinUninstaller.Models;
using WinUninstaller.Services;
using WinUninstaller.ViewModels;

internal static class Regression107
{
    internal static async Task<int> RunAsync()
    {
        var passed = 0;
        void Check(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException(description);
            Console.WriteLine("PASS " + description);
            passed++;
        }
        using var memory = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Guid.NewGuid().ToString("N"), Mode = SqliteOpenMode.Memory,
            Cache = SqliteCacheMode.Shared, Pooling = false
        }.ToString());
        memory.Open();
        // Reproduce the pre-operation-id database shape entirely in shared memory.
        using (var legacy = memory.CreateCommand())
        {
            legacy.CommandText = """
                CREATE TABLE UninstallHistory (
                    Id INTEGER PRIMARY KEY, AppId TEXT, AppName TEXT, Publisher TEXT, Version TEXT,
                    CachedIconPath TEXT, UninstallDate TEXT, ExitCode INTEGER DEFAULT 0, Success INTEGER DEFAULT 0, Notes TEXT);
                INSERT INTO UninstallHistory (Id, AppId, AppName, UninstallDate, Notes) VALUES (10,'old','Legacy','2025-01-01','original detail');
                PRAGMA user_version=2;
                """;
            legacy.ExecuteNonQuery();
        }
        var db = new DatabaseService(memory);
        Check(db.GetRecord(10) is { OperationId: null, Notes: "original detail" },
            "Schema upgrade keeps an older history row and its original notes without fabricating an operation ID");
        db.AddRecord(new() { AppName = "Visible", Outcome = "Failed" });
        db.AddRecord(new() { AppName = "Filtered out", Outcome = "Failed" });
        var history = new HistoryViewModel(db) { Search = "Visible" };
        var rows = history.Records;
        var range = history.PageRange;
        history.OpenDetails(rows.Single());
        var reportCount = history.ReadReportCount();
        Check(reportCount == 3 && history.TotalCount == 1 && history.PageRange == range && history.Records == rows &&
            history.SelectedItem == rows[0] && history.Search == "Visible", "Reading report totals preserves filtered rows, range, selection and search");
        var operation = Guid.NewGuid().ToString("N");
        var app = new InstalledApp { Id = "app", Name = "Example" };
        var stage = UninstallOperationState.Preparing;
        var launchCount = 0;
        var release = new TaskCompletionSource<UninstallService.UninstallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<UninstallService.UninstallResult> Engine() { launchCount++; stage = UninstallOperationState.Running; return release.Task; }
        var attempt = UninstallAttemptHistory.RunAsync(db, app, operation, "backup.reg", Engine, () => stage, default);
        var pending = db.GetHistory().Single(row => row.OperationId == operation);
        Check(pending.Outcome == "AttemptPending" && !pending.Success, "History row exists before the executor finishes");
        try { await UninstallAttemptHistory.RunAsync(db, app, operation, null, Engine, () => stage, default); }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19) { }
        Check(launchCount == 1, "Concurrent duplicate operation identity cannot start a second executor");
        release.SetException(new InvalidOperationException("engine failure evidence"));
        var saved = await attempt;
        var row = db.GetRecord(saved.Id)!;
        Check(row.Id == pending.Id && row.Outcome == "NeedsAttention" && !row.Success && row.ObservedExitCode is null &&
              row.Notes.Contains("Stage: Running") && row.Notes.Contains("engine failure evidence") && row.Notes.Contains("EngineException") &&
              row.Notes.Contains("0x80131509") && row.Notes.Contains("backup.reg"), "Thrown engine failure preserves phase, reason, HRESULT and backup without inventing an exit");
        db.AddRecord(new() { OperationId = operation, AppName = "Example", Outcome = "Succeeded", Success = true });
        Check(db.GetHistory().Count(r => r.OperationId == operation) == 1 && db.GetRecord(saved.Id)!.Notes == row.Notes,
            "Replay cannot duplicate the record or overwrite its first terminal evidence");

        using (var failWrite = memory.CreateCommand())
        {
            failWrite.CommandText = "CREATE TRIGGER reject_reservation BEFORE INSERT ON UninstallHistory BEGIN SELECT RAISE(ABORT,'test reservation failure'); END;";
            failWrite.ExecuteNonQuery();
            var rejected = false;
            try { await UninstallAttemptHistory.RunAsync(db, app, Guid.NewGuid().ToString("N"), null, Engine, () => stage, default); }
            catch (SqliteException) { rejected = true; }
            Check(rejected && launchCount == 1, "An unavailable durable history reservation prevents the engine from starting");
            failWrite.CommandText = "DROP TRIGGER reject_reservation";
            failWrite.ExecuteNonQuery();
        }

        var calls = 0;
        var probes = 0;
        TaskCompletionSource<ProtectionStep> worker = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new QueueProtectionService("", _ => { calls++; return worker.Task; },
            verifyRestore: _ => { probes++; return Task.FromResult(new ProtectionStep("Succeeded", RestoreSequence: 31)); },
            restoreWait: TimeSpan.FromMilliseconds(15));
        Check((await service.TrackRestoreAsync("point")).Reason == "Pending", "A deadline leaves the original restore task pending");
        Check((await service.TrackRestoreAsync("point", true)).Reason == "Pending" && calls == 1 && probes == 0,
            "Rechecking a live worker neither restarts creation nor queries prematurely");
        var hold = new QueueProtectionReport(new("Failed", "Pending"), [], "point");
        Check((await service.ResolveRestoreAsync(hold, _ => Task.FromResult("Continue"), () => false)).Decision == "Cancel",
            "Even explicit continue cannot bypass an unresolved restore outcome");
        worker.SetResult(new("Failed", "Unverified"));
        Check((await service.TrackRestoreAsync("point", true)).Reason == "Unverified" && calls == 1, "Unknown worker termination is retained");
        Check((await service.TrackRestoreAsync("point", true)).RestoreSequence == 31 && calls == 1 && probes == 1,
            "Only a read-only reconciliation can resolve an uncertain completed worker");
        var concurrentCalls = 0;
        var completion = new TaskCompletionSource<ProtectionStep>(TaskCreationOptions.RunContinuationsAsynchronously);
        var concurrent = new QueueProtectionService("", _ => { concurrentCalls++; return completion.Task; });
        var a = concurrent.TrackRestoreAsync("same");
        var b = concurrent.TrackRestoreAsync("same");
        completion.SetResult(new("Succeeded", RestoreSequence: 81));
        Check((await a).RestoreSequence == 81 && (await b).RestoreSequence == 81 &&
              (await concurrent.TrackRestoreAsync("same")).RestoreSequence == 81 && concurrentCalls == 1,
              "Two concurrent requests and a replay share a single verified creation");
        var cancellingQueue = new TaskCompletionSource<ProtectionStep>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new List<string>();
        var across = new QueueProtectionService("", label =>
        {
            seen.Add(label);
            return label == "old" ? cancellingQueue.Task : Task.FromResult(new ProtectionStep("Succeeded", RestoreSequence: 12));
        }, restoreWait: TimeSpan.FromMilliseconds(10));
        await across.TrackRestoreAsync("old");
        Check((await across.TrackRestoreAsync("new")).Reason == "Pending" && seen.SequenceEqual(["old"]),
            "A new queue cannot create while the cancelled queue's helper is running");
        cancellingQueue.SetResult(new("Succeeded", RestoreSequence: 11));
        Check((await across.TrackRestoreAsync("new")).Reason == "PreviousFinished" &&
              (await across.TrackRestoreAsync("new")).RestoreSequence == 12 && seen.SequenceEqual(["old", "new"]),
              "A completed old restore receipt cannot authorize a different queue");
        var absent = new QueueProtectionService("", _ => throw new Exception("unexpected creation"),
            verifyRestore: _ => Task.FromResult(new ProtectionStep("Failed", "NotCreated")));
        var choices = new Queue<string>(["Retry", "Continue"]);
        Check((await absent.ResolveRestoreAsync(hold, _ => Task.FromResult(choices.Dequeue()), () => false)).Decision == "Continue" &&
            choices.Count == 0, "Verified absence allows a new explicit consent decision");
        Check(QueueProtectionService.ReadRestoreResult(1, "Permission").Reason == "Unverified" &&
            QueueProtectionService.ReadRestoreResult(0, "Created:0").Reason == "Unverified", "Invalid receipts do not establish a Windows outcome");

        var recordId = saved.Id;
        var complete = new ResidualScanResult(ResidualScanState.CompletedNoFindings, []);
        using var stop = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scan = AppListViewModel.RunHistoryScanAsync(db, recordId, _ => Task.CompletedTask, async token =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return complete;
        }, "Cancelled by user", stop.Token);
        await entered.Task;
        stop.Cancel();
        Check((await scan).State == ResidualScanState.Cancelled && db.GetRecord(recordId)!.Notes.Contains("Cancelled by user") &&
            db.GetRecord(recordId)!.ResidualStatus == "ResidualScan:Cancelled", "Cancellation interrupts a live scanner and persists its terminal state and reason");
        var reads = 0;
        var changed = await AppListViewModel.RunHistoryScanAsync(db, recordId, _ => ++reads == 1 ? Task.CompletedTask :
            Task.FromException(new InvalidOperationException("Registration reappeared")), _ => Task.FromResult(complete), "Cancelled", default);
        Check(reads == 2 && changed.State == ResidualScanState.Failed && changed.Items.Count == 0 &&
            db.GetRecord(recordId)!.Notes.Contains("Registration reappeared") && db.GetRecord(recordId)!.ResidualStatus == "ResidualScan:Failed",
            "Reinstallation after scanning invalidates candidates and records the reason");
        var failure = await AppListViewModel.RunHistoryScanAsync(db, recordId, _ => Task.CompletedTask,
            _ => throw new Exception("scanner failure"), "Cancelled", default);
        Check(failure.State == ResidualScanState.Failed && db.GetRecord(recordId)!.Notes.Contains("scanner failure"), "A scanner exception cannot leave history at Scanning");
        Check(WebUiProtocol.CanDispatch("cancelHistoryScan", false, true, false) &&
            !WebUiProtocol.CanDispatch("deleteReviewedResiduals", false, true, false), "A busy scanner accepts cancellation while deletion remains blocked");

        var stamp = new CsvExportService.InventoryStamp();
        var first = DateTimeOffset.Parse("2026-11-23T01:02:03+03:00", System.Globalization.CultureInfo.InvariantCulture);
        Check(!stamp.CanExport("Loaded", false), "CSV is unavailable before the first complete inventory");
        stamp.Observe(true, first);
        Check(stamp.CanExport("Loaded", false) && !stamp.CanExport("Loading", true), "A complete inventory enables export; refreshing blocks it");
        stamp.Observe(false, first.AddMinutes(1));
        Check(!stamp.CanExport("Failed", false) && !stamp.CanExport("Partial", false) && stamp.LastComplete == first,
            "Failed and partial refreshes preserve the last complete timestamp and block stale CSV");
        stamp.Observe(true, first.AddMinutes(2));
        Check(stamp.CanExport("Empty", false) && stamp.LastComplete > first, "A subsequent complete empty inventory has a new export timestamp");
        Console.WriteLine($"RESULT {passed} passed; SQLite memory mode and injected operations only");
        return 0;
    }
}
