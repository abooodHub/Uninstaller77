using System.IO;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;
using WinUninstaller.Models;
using WinUninstaller.Services;

internal static class RemovalVerificationRegression
{
    private const string Key = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App 208650";

    internal static async Task<int> RunAsync()
    {
        var passed = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            Console.WriteLine("PASS " + message);
            passed++;
        }

        var user64 = UninstallRegistration.ResolveLocation(@"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\App1");
        var machine64 = UninstallRegistration.ResolveLocation(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\App1");
        var machine32 = UninstallRegistration.ResolveLocation(@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\App1");
        var user32 = UninstallRegistration.ResolveLocation(@"HKCU\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\App1");
        Check(user64.Hive == RegistryHive.CurrentUser && user64.View == RegistryView.Registry64 &&
            machine64.Hive == RegistryHive.LocalMachine && machine64.View == RegistryView.Registry64,
            "64-bit HKCU and HKLM registration paths resolve to the intended hive and view");
        Check(machine32.Hive == RegistryHive.LocalMachine && machine32.View == RegistryView.Registry32 &&
            machine32.SubKeyPath.StartsWith(@"SOFTWARE\Microsoft", StringComparison.OrdinalIgnoreCase) &&
            user32.Hive == RegistryHive.CurrentUser && user32.View == RegistryView.Registry32,
            "32-bit HKCU and HKLM WOW6432Node paths resolve to the 32-bit view without double redirection");

        var app = new InstalledApp { Id = Key, Name = "Batman: Arkham Knight", Publisher = "Warner Bros. Interactive Entertainment", RegistryKeyPath = Key };
        var pathIdentity = new InstalledApp { Name = "AnyDesk", Publisher = "AnyDesk Software GmbH",
            InstallLocation = Path.Combine(Path.GetTempPath(), "AnyDesk") };
        var samePath = new RegistryRegistrationSnapshot(true, true, false, "AnyDesk", "AnyDesk Software GmbH",
            InstallLocation: "\"" + pathIdentity.InstallLocation.Replace('\\', '/') + "/\"");
        Check(UninstallRegistration.MatchesIdentity(pathIdentity, samePath),
            "Quoted and slash-normalized installation locations identify the same product.");
        Check(!UninstallRegistration.MatchesIdentity(pathIdentity, samePath with { InstallLocation = @"C:\OtherProduct" }) &&
            !UninstallRegistration.MatchesIdentity(pathIdentity, samePath with { DisplayName = "Other product" }) &&
            !UninstallRegistration.MatchesIdentity(pathIdentity, samePath with { Publisher = "Other publisher" }),
            "Different locations, names and publishers remain unverified.");
        var transient = new TimelineRegistrationProvider([samePath with { DisplayName = "Other product" }, new(false, false, false)]);
        Check(await UninstallRegistration.VerifyRemovalAsync(
            new InstalledApp { Name = pathIdentity.Name, Publisher = pathIdentity.Publisher,
                InstallLocation = pathIdentity.InstallLocation, RegistryKeyPath = Key }, transient, _ => Task.CompletedTask)
            == VerificationStatus.VerifiedRemoved && transient.ReadCount == 2,
            "A transient identity mismatch is rechecked until absence is independently observed.");
        var replacement = new TimelineRegistrationProvider([samePath with { DisplayName = "Other product" }]);
        Check(await UninstallRegistration.VerifyRemovalAsync(
            new InstalledApp { Name = pathIdentity.Name, Publisher = pathIdentity.Publisher,
                InstallLocation = pathIdentity.InstallLocation, RegistryKeyPath = Key }, replacement, _ => Task.CompletedTask)
            == VerificationStatus.Unknown, "A persistent different identity never confirms removal.");
        var memory = new MemoryRegistrationProvider();
        memory.Set(RegistryHive.LocalMachine, RegistryView.Registry64,
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App 208650", new(true, false, false));
        Check(UninstallRegistration.Read(Key, memory, app).State == UninstallRegistration.Presence.Absent,
            "An empty Steam App 208650 key does not prove the game is still installed");
        memory.Set(RegistryHive.LocalMachine, RegistryView.Registry64,
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App 208650", new(true, true, false));
        Check(UninstallRegistration.Read(Key, memory, app).State == UninstallRegistration.Presence.Unknown,
            "A non-empty orphan key without DisplayName remains unresolved, not installed or removed");
        memory.Set(RegistryHive.LocalMachine, RegistryView.Registry64,
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App 208650",
            new(true, true, false, "Batman: Arkham Knight", "Warner Bros. Interactive Entertainment"));
        Check(UninstallRegistration.Read(Key, memory, app).State == UninstallRegistration.Presence.Present,
            "A matching DisplayName and publisher establish the registered product identity");
        memory.Set(RegistryHive.LocalMachine, RegistryView.Registry64,
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App 208650",
            new(true, true, false, "Batman: Arkham Knight", "Different Publisher"));
        Check(UninstallRegistration.Read(Key, memory, app).State == UninstallRegistration.Presence.Unknown,
            "A reused registration key for a different publisher is not treated as the selected product");

        Check((await QueueReviewVerifier.ObserveAsync(app, null, null, memory)).State == "Unknown",
            "Queue review uses the original identity when a different publisher reuses its key.");

        var afterRestart = new QueueJournalItem("fixture", app, UninstallOperationState.Failed, DateTimeOffset.Now, DateTimeOffset.Now);
        Check(QueueReviewVerifier.ClassifyPresentAfterRestart(afterRestart, new() { Name = "Different product" }).State == "Unknown",
            "A second read returning another product is inconclusive even without a generation number.");
        var present = new RegistryRegistrationSnapshot(true, true, false,
            "Batman: Arkham Knight", "Warner Bros. Interactive Entertainment");
        var ticks = 0;
        var delayed = new UninstallService(null, new TimelineRegistrationProvider([present, present, new(false, false, false)]),
            duration => { ticks++; return Task.CompletedTask; });
        Check(UninstallService.IsDelegatingLauncher(@"C:\Games\Steam.exe") && !UninstallService.IsDelegatingLauncher("notsteam.exe") &&
            await delayed.WaitForLauncherRemovalAsync(app, TimeSpan.FromSeconds(10), null, default) == VerificationStatus.VerifiedRemoved && ticks == 3,
            "A delayed Steam removal is confirmed by identity without redispatch.");
        ticks = 0;
        var pending = new UninstallService(null, new TimelineRegistrationProvider([present, present, present]),
            _ => { ticks++; return Task.CompletedTask; });
        Check(await pending.WaitForLauncherRemovalAsync(app, TimeSpan.FromSeconds(4), null, default) == VerificationStatus.StillPresent && ticks == 2,
            "An unchanged registration stays unresolved at the configured deadline.");
        Check(await pending.WaitForLauncherRemovalAsync(app, TimeSpan.FromSeconds(4), () => true, default) == VerificationStatus.StillPresent && ticks == 2,
            "Queue stop prevents more polls and never implies removal.");
        foreach (var disappears in new[] { true, false })
        {
            var games = new[] { app, new InstalledApp { Id = "two" }, new InstalledApp { Id = "three" } };
            var dispatched = new List<string>();
            var provider = new TimelineRegistrationProvider([present, new(!disappears, !disappears, false, app.Name, app.Publisher)]);
            var service = new UninstallService(null, provider, _ => Task.CompletedTask);
            var result = await BatchUninstallCoordinator.RunAsync(games, async game =>
            {
                dispatched.Add(game.Id);
                var status = game == app
                    ? await service.WaitForLauncherRemovalAsync(game, TimeSpan.FromSeconds(4), null, default)
                    : VerificationStatus.VerifiedRemoved;
                return UninstallService.InterpretCompletedProcessResult(0, status, false);
            }, () => false);
            Check(disappears
                ? result.Successful == 3 && dispatched.SequenceEqual(games.Select(g => g.Id))
                : result.NeedsUserAttention && result.Skipped == 2 && dispatched.SequenceEqual([app.Id]),
                disappears ? "Delayed confirmation advances the three-game queue exactly once per game."
                    : "Unconfirmed launcher exit leaves both remaining games undispatched.");
        }
        var timeline = new TimelineRegistrationProvider(
            [present, present, present, present, present, new(true, false, false)]);
        var timelineService = new UninstallService(TimeSpan.FromSeconds(1), timeline, _ => Task.CompletedTask);
        UninstallService.SeedCompletedEvidenceForTests(app.Id, 0);
        try
        {
            var early = await timelineService.RetryVerificationAsync(app);
            Check(!early.Success && early.Verification == VerificationStatus.Unknown &&
                BatchUninstallCoordinator.Classify(early) == BatchItemState.NeedsAttention,
                "Exit code zero with a still-registered product is unresolved and stops the batch");
            var late = await timelineService.RetryVerificationAsync(app);
            Check(late.Success && late.Verification == VerificationStatus.VerifiedRemoved && timeline.ReadCount == 6,
                "A later read-only recheck confirms delayed removal without relaunching the uninstaller");
        }
        finally { UninstallService.ClearCompletedEvidenceForTests(); }

        Check(BatchUninstallCoordinator.Classify(UninstallService.InterpretCompletedProcessResult(1603, VerificationStatus.StillPresent, false)) == BatchItemState.Failed,
            "A nonzero completed EXE exit with matching product identity remains a real failure");
        var msiPending = UninstallService.InterpretCompletedProcessResult(0, VerificationStatus.StillPresent, true);
        Check(!msiPending.Success && msiPending.Verification == VerificationStatus.Unknown &&
            BatchUninstallCoordinator.Classify(msiPending) == BatchItemState.NeedsAttention,
            "An MSI zero exit with a still-present product is pending verification, not success");
        Check(UninstallService.InterpretCompletedProcessResult(0, VerificationStatus.VerifiedRemoved, true).Success &&
            !UninstallService.InterpretCompletedProcessResult(1605, VerificationStatus.VerifiedRemoved, true).Success,
            "MSI success requires independent product absence, while unknown-product exit remains a failure");
        const string package = "Microsoft.WindowsCalculator_11.2411.0.0_x64__8wekyb3d8bbwe";
        const string operationId = "1f40a6f9ff4f4615b09e865f6260d27a";
        var removedReceipt = new MsixDeploymentService.Receipt(operationId, package, "Removed", "", "");
        var packageStillPresent = new MsixDeploymentService.PackageState(VerificationStatus.StillPresent, "", "", 4);
        var packageAbsent = new MsixDeploymentService.PackageState(VerificationStatus.VerifiedRemoved, "", "", 4);
        Check(!MsixDeploymentService.Evaluate(0, removedReceipt, packageStillPresent, "").Success &&
            MsixDeploymentService.Evaluate(0, removedReceipt, packageAbsent, "").Success,
            "MSIX requires a matching deployment receipt and a separate package-state query");
        Check(BatchUninstallCoordinator.Classify(UninstallService.IncompleteProcessResult(false, null)) == BatchItemState.NeedsAttention &&
            BatchUninstallCoordinator.Classify(new(false, -2, VerificationStatus.Unknown, "Cancelled", "No launch", "Cancelled")) == BatchItemState.Cancelled,
            "Timeout uncertainty and explicit cancellation remain distinct outcomes");

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Guid.NewGuid().ToString("N"), Mode = SqliteOpenMode.Memory,
            Cache = SqliteCacheMode.Shared, Pooling = false
        }.ToString());
        connection.Open();
        var db = new DatabaseService(connection);
        var operation = Guid.NewGuid().ToString("N");
        var attempt = new UninstallRecord { OperationId = operation, AppId = app.Id, AppName = app.Name, Outcome = "AttemptPending" };
        db.BeginAttempt(attempt);
        attempt.Outcome = "NeedsAttention"; attempt.Notes = "Initial launcher exit=0; registration still present.";
        attempt.ExitCode = 0; attempt.ExitObserved = true;
        db.AddRecord(attempt);
        var reconciled = db.ReconcileVerifiedRemoval(operation, "Later read-only check: exact product identity absent.");
        var saved = db.GetRecord(attempt.Id)!;
        Check(reconciled && saved.Success && saved.Outcome == "Succeeded" && saved.ExitCode == 0 &&
            saved.Notes.Contains("Initial launcher exit=0") && saved.Notes.Contains("Later read-only check"),
            "SQLite updates the current outcome after later proof while retaining original attempt evidence");

        Console.WriteLine($"Removal verification regressions passed: {passed}");
        return 0;
    }

    private sealed class MemoryRegistrationProvider : IUninstallRegistrationProvider
    {
        private readonly Dictionary<(RegistryHive Hive, RegistryView View, string Path), RegistryRegistrationSnapshot> _items = new();
        public void Set(RegistryHive hive, RegistryView view, string path, RegistryRegistrationSnapshot value) => _items[(hive, view, path.ToUpperInvariant())] = value;
        public RegistryRegistrationSnapshot Read(RegistryHive hive, RegistryView view, string subKeyPath) =>
            _items.TryGetValue((hive, view, subKeyPath.ToUpperInvariant()), out var value) ? value : new(false, false, false);
    }

    private sealed class TimelineRegistrationProvider(params RegistryRegistrationSnapshot[] timeline) : IUninstallRegistrationProvider
    {
        private int _readCount;
        public int ReadCount => _readCount;
        public RegistryRegistrationSnapshot Read(RegistryHive hive, RegistryView view, string subKeyPath)
        {
            var index = Interlocked.Increment(ref _readCount) - 1;
            return timeline[Math.Min(index, timeline.Length - 1)];
        }
    }
}
