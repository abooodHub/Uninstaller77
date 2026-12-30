using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using WinUninstaller.Models;
using WinUninstaller.Services;
using WinUninstaller.ViewModels;

internal static class ReliabilityLifecycle
{
    private sealed class Registration : IUninstallRegistrationProvider
    {
        public RegistryRegistrationSnapshot Value { get; set; } = new(false, false, false);
        public RegistryRegistrationSnapshot Read(RegistryHive hive, RegistryView view, string path) => Value;
    }

    public static int Run()
    {
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (var color in new[] { "AccentGreen", "AccentRed", "AccentPeach", "AccentBlue" })
            application.Resources[color] = System.Windows.Media.Brushes.Gray;
        Exception? failure = null;
        application.Startup += async (_, _) =>
        {
            try { await TestAsync(); }
            catch (Exception ex) { failure = ex; }
            finally { application.Shutdown(); }
        };
        application.Run();
        if (failure is not null) throw new InvalidOperationException("Lifecycle regression failed", failure);
        return 0;
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }

    private static async Task TestAsync()
    {
        // A command-free fixture under LocalAppData is intentionally review-only.
        // Keep this eligible install fixture in an isolated directory in the test workspace.
        var root = Directory.CreateDirectory(Path.Combine(Environment.CurrentDirectory, "_build", "tests", "u77-lifecycle-" + Guid.NewGuid().ToString("N"))).FullName;
        var data = Directory.CreateDirectory(Path.Combine(root, "SyntheticProduct")).FullName;
        var leftover = Path.Combine(data, "fixture.txt");
        await File.WriteAllTextAsync(leftover, "fixture");
        var app = new InstalledApp { Id = Guid.NewGuid().ToString("N"), Name = "SyntheticProduct", Publisher = "Fixture",
            InstallLocation = data, Source = "Fixture", RegistryKeyPath = @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + Guid.NewGuid().ToString("N") };
        var registration = new Registration();
        AppListViewModel Open(DatabaseService db, QueueJournal journal) => new(new(),
            new(new(), Path.Combine(root, "icons")), db, new(TimeSpan.FromSeconds(2), registration, _ => Task.CompletedTask), new(), journal)
            { UseWebUi = true };
        var journal = new QueueJournal(Path.Combine(root, "tracked"));
        var db = new DatabaseService(Path.Combine(root, "tracked.db"));
        using (var vm = Open(db, journal))
        {
            int launches = 0;
            await vm.RunQueueAsync([app], false, true, async target =>
            {
                launches++;
                registration.Value = new(true, true, false, target.Name, target.Publisher);
                Require(UninstallRegistration.ReadExpected(target, registration).State == UninstallRegistration.Presence.Present,
                    "The synthetic product is present when its command-free test dispatch begins.");
                using var process = UninstallerProcess.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                    "/d /c exit 0") { UseShellExecute = false, CreateNoWindow = true });
                Require(await process.WaitAsync(TimeSpan.FromSeconds(10), null) && process.IsRemovalBoundaryComplete &&
                    process.ObservedExitCode == 0, "The process tracker observed completion of the harmless fixture process.");
                registration.Value = new(false, false, false);
                var verified = await UninstallRegistration.VerifyRemovalAsync(target, registration, _ => Task.CompletedTask);
                return UninstallService.InterpretCompletedProcessResult(process.ObservedExitCode!.Value, verified, false);
            }, protect: false);
            var row = journal.Read()!.Items.Single();
            var record = db.GetHistory().Single(r => r.OperationId == row.OperationId);
            Console.WriteLine($"Queue {row.State}/{vm.BatchState}, history {record.Outcome}, results {vm.BatchResults.Count}, review {vm.IsResidualOpen}");
            foreach (var candidate in vm.ResidualReviewGroups.SelectMany(g => g.Items))
                Console.WriteLine($"Review {candidate.Type}: {candidate.Path}, eligible={candidate.CanClean}, selected={candidate.IsSelected}, {candidate.Reason}");
            Require(launches == 1 && row.State == UninstallOperationState.Completed && vm.BatchState == BatchQueueState.Succeeded &&
                record.Success && record.Outcome == "Succeeded" && vm.BatchResults.Count == 1 && vm.IsResidualOpen &&
                vm.ResidualReviewGroups.Single().Items.Any(i => i.Path == leftover && i.CanClean && !i.IsSelected),
                "Process verification, queue, post-removal discovery, review, result and SQLite agree.");
        }
        var timeoutJournal = new QueueJournal(Path.Combine(root, "timeout"));
        var started = DateTimeOffset.Now;
        var timedOut = new QueueJournalItem(Guid.NewGuid().ToString("N"), app, UninstallOperationState.NeedsUserAttention,
            started, null, FailureCode: "UninstallTimeout");
        var untouched = Enumerable.Range(0, 4).Select(index => new QueueJournalItem(Guid.NewGuid().ToString("N"),
            new InstalledApp { Id = "queued-" + index, Name = "Synthetic peer " + index },
            UninstallOperationState.Cancelled, null, started, "Not started.")).ToArray();
        timeoutJournal.Save(new(Guid.NewGuid().ToString("N"), started, false, true, [timedOut, .. untouched]));
        using (var paused = Open(db, timeoutJournal))
        {
            await paused.RecoverInterruptedQueueAsync();
            await paused.RetryQueueVerificationAsync();
            Require(paused.NeedsQueueReview && paused.BatchCompleted == 1 && paused.BatchSkipped == 4 &&
                paused.BatchResults.Count(row => row.State == BatchItemState.NeedsAttention) == 1 &&
                !paused.BatchResults.Any(row => row.State == BatchItemState.Cancelled) &&
                timeoutJournal.Read()!.Items.Skip(1).All(row => row.StartedAt is null),
                "One timed-out attempt with no observed exit stays unresolved and all four unstarted peers remain skipped.");
            Require(!QueueReviewVerifier.NeverStarted(untouched[0] with { StartedAt = started, Message = "Cancelled by user." }),
                "An actual cancellation after dispatch is distinct from an unstarted queue entry.");
        }
        foreach (bool hasWaiting in new[] { false, true })
        {
            var op = Guid.NewGuid().ToString("N");
            var recoveryDb = new DatabaseService(Path.Combine(root, op + ".db"));
            var record = new UninstallRecord { OperationId = op, AppId = app.Id, AppName = app.Name, Outcome = "AttemptPending" };
            recoveryDb.BeginAttempt(record);
            record.Outcome = "NeedsAttention"; record.Notes = "Original launcher observation"; record.ExitCode = 0; record.ExitObserved = true;
            recoveryDb.AddRecord(record);
            var recovered = new QueueJournal(Path.Combine(root, op));
            var now = DateTimeOffset.Now;
            var items = new List<QueueJournalItem> { new(op, app, UninstallOperationState.NeedsUserAttention, now, null,
                ExitCode: 0, FailureCode: "LauncherCompletedRemovalPending") };
            if (hasWaiting) items.Add(new(Guid.NewGuid().ToString("N"), new InstalledApp { Id = "waiting", Name = "Never launched" },
                UninstallOperationState.Idle, null, null));
            recovered.Save(new(Guid.NewGuid().ToString("N"), now, true, false, items));
            using var vm = Open(recoveryDb, recovered);
            await vm.RecoverInterruptedQueueAsync();
            Require(vm.NeedsQueueReview, "Recovery displays the pending original attempt.");
            await vm.RetryQueueVerificationAsync();
            var persisted = recovered.Read()!;
            var saved = recoveryDb.GetRecord(record.Id)!;
            Require(!vm.NeedsQueueReview && !vm.HasPendingQueueReview && !persisted.Active &&
                vm.OperationState == UninstallOperationState.Completed && persisted.Items[0].State == UninstallOperationState.Completed &&
                vm.BatchState == (hasWaiting ? BatchQueueState.CompletedWithSkips : BatchQueueState.Succeeded) &&
                saved.Success && saved.Notes.Contains("Original launcher observation") &&
                (!hasWaiting || persisted.Items[1].StartedAt is null && persisted.Items[1].State == UninstallOperationState.Idle),
                "Late recovery converges in the window, journal and History without dispatching any waiting application.");
        }
    }
}
