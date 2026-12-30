using Microsoft.Data.Sqlite;
using WinUninstaller.Models;
using WinUninstaller.ViewModels;
using WinUninstaller.Services;

internal static class WorkflowChecks
{
    // Exercise the production source readers without calling the wrapper which appends the application log.
    // This opt-in diagnostic emits only aggregate counts. It never runs an uninstaller.
    internal static async Task<int> ObserveLocalCatalogAsync()
    {
        const System.Reflection.BindingFlags readers = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
        var service = typeof(RegistryDiscoveryService);
        var readHive = service.GetMethod("ScanHive", readers)!.CreateDelegate<Func<Microsoft.Win32.RegistryKey, string,
            string, string, Dictionary<string, InstalledApp>, CancellationToken, RegistryDiscoveryService.DiscoveryDiagnostic>>();
        var readPackages = service.GetMethod("DiscoverMsixApps", readers)!.CreateDelegate<Func<Dictionary<string, InstalledApp>,
            CancellationToken, RegistryDiscoveryService.DiscoveryDiagnostic>>();
        var apps = new Dictionary<string, InstalledApp>(StringComparer.OrdinalIgnoreCase);
        var sources = new List<RegistryDiscoveryService.DiscoveryDiagnostic>();
        foreach (var (hive, name) in new[] { (Microsoft.Win32.Registry.LocalMachine, "HKLM"), (Microsoft.Win32.Registry.CurrentUser, "HKCU") })
        {
            sources.Add(readHive(hive, RegistryDiscoveryService.UninstallPath64, name, "64-bit", apps, default));
            sources.Add(readHive(hive, RegistryDiscoveryService.UninstallPath32, name, "32-bit", apps, default));
        }
        sources.Add(readPackages(apps, default));
        foreach (var source in sources)
            Console.WriteLine($"{source.Source}: accepted={source.Accepted}, scanned={source.Scanned}, errors={source.Errors + source.SourceErrors}, timeout={source.TimedOut}");
        var package = apps.Values.FirstOrDefault(app => app.Source == "MSIX" && MsixDeploymentService.ValidIdentity(app.Id));
        var verification = package is null ? null : await MsixDeploymentService.QueryAsync(package.Id);
        Console.WriteLine("Independent family verification: " + (verification?.Verification.ToString() ?? "no eligible package"));
        var startup = StartupInventoryService.Scan(includeIcons: false);
        var extensionErrors = new List<BrowserExtensionInventoryService.ScanDiagnostic>();
        var extensions = BrowserExtensionInventoryService.ScanCurrentUser(extensionErrors.Add);
        Console.WriteLine($"Startup entries={startup.Items.Count}, failed sources={startup.FailedSources}; extensions={extensions.Count}, diagnostics={extensionErrors.Count}");
        var health = new List<SoftwareHealthScan.Result>();
        SoftwareHealthScan.Scan(new(apps.Values.ToArray(), true, sources.All(s => s.Errors + s.SourceErrors == 0 && !s.TimedOut)),
            _ => [], null, health.Add, default);
        Console.WriteLine("Health (history excluded; folder not selected): " + string.Join(", ", health.Select(r => $"{r.Key}={r.State}")));
        return sources.Any(s => s.TimedOut || s.Errors + s.SourceErrors > 0) || verification?.Verification != VerificationStatus.StillPresent ? 1 : 0;
    }

    internal static async Task<int> RunAsync()
    {
        var checks = 0;
        void Check(bool pass, string label)
        {
            if (!pass) throw new InvalidOperationException(label);
            Console.WriteLine("PASS " + label);
            checks++;
        }
        var retries = 0;
        var protection = new QueueProtectionService("", _ => Task.FromResult(++retries == 1
            ? new ProtectionStep("Failed", "RateLimit") : new ProtectionStep("Succeeded", RestoreSequence: 42)));
        var failed = new QueueProtectionReport(new("Failed", "Permission"), [], "Queue point");
        var pending = new TaskCompletionSource<string>();
        var gate = protection.ResolveRestoreAsync(failed, _ => pending.Task, () => false);
        Check(!gate.IsCompleted && retries == 0, "A failed restore point waits for a new decision");
        pending.SetResult("Cancel");
        Check((await gate).Decision == "Cancel" && retries == 0, "Cancel releases the wait without retrying");
        var reasons = new List<string>();
        var recovered = await protection.ResolveRestoreAsync(failed, report =>
        {
            reasons.Add(report.Restore.Reason);
            return Task.FromResult("Retry");
        }, () => false);
        Check(recovered.Restore.RestoreSequence == 42 && reasons.SequenceEqual(["Permission", "RateLimit"]),
            "Each retry presents the current reason until a verified point is available");
        Check((await protection.ResolveRestoreAsync(failed, _ => Task.FromResult("Continue"), () => false)).Decision == "Continue",
            "Explicit consent applies to the current request");
        var missingEvidence = await protection.ResolveRestoreAsync(failed with { Restore = new("Succeeded") },
            _ => Task.FromResult("Cancel"), () => false);
        Check(missingEvidence.Decision == "Cancel" && missingEvidence.Restore.Reason == "Unverified",
            "A reported success without a new restore sequence still requires a decision");
        var stopped = false;
        var cancelled = await protection.ResolveRestoreAsync(failed, _ => { stopped = true; return Task.FromResult("Continue"); }, () => stopped);
        var launches = 0;
        var run = await BatchUninstallCoordinator.RunAsync([new InstalledApp { Name = "Example" }], _ =>
        {
            launches++;
            throw new InvalidOperationException("Unexpected launch");
        }, () => cancelled.Decision == "Cancel");
        Check(run.Stopped && launches == 0 && run.Skipped == 1, "Stop wins over consent and skips the first executor");
        const string queueId = "84cc30cffb5b42b79af65c97aea30cf9";
        var timestamp = new DateTimeOffset(2026, 11, 22, 15, 9, 3, TimeSpan.FromHours(3));
        string? requested = null;
        var naming = new QueueProtectionService("", name => { requested = name; return Task.FromResult(new ProtectionStep("Succeeded", RestoreSequence: 7)); });
        var named = await naming.PrepareAsync(queueId, timestamp, [new InstalledApp { Source = "MSIX" }], true, () => false);
        Check(requested == "U77 20261122 (1) " + queueId && named.PointName == requested &&
            named.Backups.Single().Result.Reason == "NoRegistryBranch", "Bounded restore name includes date, count and complete queue identity");
        var currentExe = Environment.ProcessPath ?? throw new InvalidOperationException("Process path unavailable");
        foreach (var type in new[] { InstallType.StandardExe, InstallType.InnoSetup, InstallType.Nsis, InstallType.InstallShield, InstallType.Squirrel })
        {
            var registration = new InstalledApp { InstallerType = type, UninstallString = $"\"{currentExe}\" /registered" };
            var command = RegisteredUninstallCommand.PrepareLaunch(registration, preferQuiet: true);
            var arguments = type == InstallType.InnoSetup ? "/registered /VERYSILENT /SUPPRESSMSGBOXES /NORESTART" : "/registered";
            Check(command.Executable == currentExe && command.Arguments == arguments && !command.IsMsi, "Validated command without launch for " + type);
        }
        const string product = "{317BF8B9-964C-4639-A89F-73F5241E2823}";
        var msi = RegisteredUninstallCommand.PrepareLaunch(new InstalledApp { RegistryKeyPath = product,
            InstallerType = InstallType.Msi, UninstallString = "msiexec /i" + product }, true);
        Check(msi.IsMsi && msi.Arguments == "/X " + product + " /norestart /qn", "MSI preparation preserves product identity and converts install to removal without executing it");
        var catalog = new[] {
            new InstalledApp { Name = "One", Source = "MSIX", Publisher = "Bravo", Version = "v4", IsBuiltInWindowsApp = true, InstallDate = "20210102" },
            new InstalledApp { Name = "Three", Source = "MSIX", Publisher = "Zulu", Version = "v2", IsThirdPartyWindowsApp = true },
            new InstalledApp { Name = "Two", Publisher = "Alpha", IsLogged = true, EstimatedSizeKB = 512000,
                InstallDate = DateTime.Now.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) } };
        List<InstalledApp> Query(AppCategory category, SortMode sort = SortMode.NameAsc, string? search = null) =>
            AppListViewModel.QueryApps(catalog, category, sort, search);
        Check(Query(AppCategory.All).Count == 3 && Query(AppCategory.Logged).Single() == catalog[2] &&
            Query(AppCategory.Large).Single() == catalog[2] && Query(AppCategory.Recent).Single() == catalog[2], "Desktop categories apply actual logged, size and date rules");
        Check(Query(AppCategory.Store).Count == 2 && Query(AppCategory.WindowsApps).Single() == catalog[0] &&
            Query(AppCategory.ThirdPartyApps).Single() == catalog[1], "Store, built-in and third-party categories keep separate memberships");
        Check(Query(AppCategory.All, search: "tHReE").Single() == catalog[1] && Query(AppCategory.All, search: "brAvO").Single() == catalog[0] &&
            Query(AppCategory.All, search: "V4").Single() == catalog[0], "Case-insensitive catalog search covers name, publisher and version");
        Check(Query(AppCategory.All, SortMode.DateAsc).First() == catalog[0] && Query(AppCategory.All, SortMode.DateDesc).First() == catalog[2] &&
            Query(AppCategory.All, SortMode.DateDesc).Last() == catalog[1] && Query(AppCategory.All, SortMode.PublisherAsc).First() == catalog[2],
            "Date sorting in both directions puts missing dates last, publisher sort uses publisher");
        var csv = CsvExportService.FilteredResults(Query(AppCategory.Store, search: "v4"));
        Check(csv.Count == 2 && csv[1].StartsWith("\"One\",\"Bravo\"", StringComparison.Ordinal) &&
            CsvExportService.Cell(" =4") == "\"' =4\"", "CSV includes the filtered result only and escapes spreadsheet formulas");
        var pair = new[] { new InstalledApp { Name = "First" }, new InstalledApp { Name = "Next" } };
        var removed = new UninstallService.UninstallResult(true, 0, VerificationStatus.VerifiedRemoved, "Verified", "", ExitObserved: true);
        var current = new TaskCompletionSource<UninstallService.UninstallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var heldQueue = BatchUninstallCoordinator.RunAsync([pair[0]], _ => current.Task, () => false);
        var secondStarted = false;
        var refused = false;
        try { await BatchUninstallCoordinator.RunAsync(pair, _ => { secondStarted = true; return Task.FromResult(removed); }, () => false); }
        catch (InvalidOperationException) { refused = true; }
        finally { current.SetResult(removed); }
        Check((await heldQueue).Successful == 1 && refused && !secondStarted, "A concurrent queue is rejected before a second executor starts");
        var uncertainRun = await BatchUninstallCoordinator.RunAsync(pair, _ => Task.FromResult(
            new UninstallService.UninstallResult(true, 0, VerificationStatus.Unknown, "No evidence", "", ExitObserved: true)), () => false);
        Check(uncertainRun.Successful == 0 && uncertainRun.NeedsUserAttention && uncertainRun.Skipped == 1,
            "Even a zero exit and positive request flag cannot advance to the next app without verification");
        var incomplete = await BatchUninstallCoordinator.RunAsync(pair, _ => Task.FromResult(
            new UninstallService.UninstallResult(false, 0, VerificationStatus.StillPresent, "Registered", "", "RemovalNotObserved", true)), () => false);
        Check(incomplete.Successful == 0 && incomplete.Stopped && incomplete.Skipped == 1,
            "Still-registered after a no-op stops the remaining queue");
        var vendorRefusal = new UninstallService.UninstallResult(false, 1603, VerificationStatus.StillPresent, "Vendor refusal", "", "MsiInstallFailure", true);
        var continued = await BatchUninstallCoordinator.RunAsync(pair, app => Task.FromResult(app == pair[0] ? vendorRefusal : removed), () => false);
        Check(continued.Successful == 1 && continued.Failed == 1 && continued.Items[0].ExitCode == 1603 &&
            continued.State == BatchQueueState.PartialFailure, "A completed per-app refusal preserves its own evidence and the other confirmed app can proceed");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = Guid.NewGuid().ToString("N"),
            Mode = SqliteOpenMode.Memory, Cache = SqliteCacheMode.Shared, Pooling = false }.ToString();
        using var memory = new SqliteConnection(connectionString);
        memory.Open();
        var db = new DatabaseService(memory);
        for (var index = 0; index < 112; index++)
            db.AddRecord(new UninstallRecord { AppId = "Owned", AppName = index == 3 ? "Distinct" : "Editor",
                Publisher = "Vendor", Outcome = "Failed", Notes = "Review %_ data", ExitObserved = false });
        var first = db.GetHistoryPage(false, null, 100, "EDITOR");
        var second = db.GetHistoryPage(false, first[^1].Id, 100, "editor");
        Check(first.Count == 100 && second.Count == 11 && !first.Select(r => r.Id).Intersect(second.Select(r => r.Id)).Any(),
            "Filtered keyset pagination has no gaps or duplicates");
        Check(db.GetHistory(false, "Editor").Count == 111 && db.CountHistory(false, null, "%_") == 112
            && db.GetHistory(false, "Distinct").Single().ObservedExitCode is null, "Export and counts use the entire literal filter without inventing exit evidence");
        Check(HistoryOutcome.Normalize(false, "Partial") == "Partial" && HistoryOutcome.Normalize(false, "Succeeded") == "NeedsAttention",
            "Partial and contradictory history retain distinct results");
        var apps = new InstalledApp[] { new() { Name = "Tool", Publisher = "Publisher", Version = "1.0", Source = "Registry" },
            new() { Name = "Tool", Publisher = "Publisher", Version = "2.0", Source = "Registry" } };
        var results = new List<SoftwareHealthScan.Result>();
        SoftwareHealthScan.Scan(new(apps, true, true), _ => [], null, results.Add, default);
        Check(results.Select(r => r.Key).Distinct().Count() == 9 && results.Single(r => r.Key == "outdated").Count == 1 &&
            results.Single(r => r.Key == "packages").State == "ChooseFolder", "All nine read-only checks publish results and local version evidence");
        using var cancel = new CancellationTokenSource();
        var completed = 0;
        try { SoftwareHealthScan.Scan(new(apps, true, true), _ => [], null, _ => { completed++; cancel.Cancel(); }, cancel.Token); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        Check(completed == 1, "Cancelling after the first section prevents all later checks");
        Check(SoftwareHealthScan.IsPossibleSetupFile("Uninstaller77-Setup.exe") && !SoftwareHealthScan.IsPossibleSetupFile("unins000.exe"),
            "A setup for an uninstall tool remains discoverable");
        Console.WriteLine($"RESULT {checks} passed; memory database, read-only observations, no uninstallers or restore points");
        return 0;
    }
}
