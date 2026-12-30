using System.IO;
using WinUninstaller.Models;
using WinUninstaller.Services;

internal static class ResidualDiscoveryChecks
{
    internal static int Run()
    {
        var root = Directory.CreateTempSubdirectory("u77-residual-").FullName;
        var folder = Path.Combine(root, "Fixture");
        Directory.CreateDirectory(folder);
        var app = new InstalledApp { Name = "Fixture", Publisher = "Test Publisher",
            Id = "fixture", RegistryKeyPath = @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Fixture",
            DisplayIcon = Path.Combine(folder, "Fixture.exe") + ",0",
            UninstallString = "\"" + Path.Combine(folder, "uninstall.exe") + "\" /S" };
        void Check(bool condition, string message)
        { if (!condition) throw new InvalidOperationException(message); Console.WriteLine("PASS " + message); }
        Check(ResidualScanService.DiscoveryRoot(app) == folder && app.InstallLocation == "", "Two former paths establish a discovery root without granting cleanup.");
        var resources = Directory.CreateDirectory(Path.Combine(folder, "resources")).FullName;
        var config = Path.Combine(resources, "app-update.yml");
        File.WriteAllText(config, "updaterCacheDirName: other-name-updater");
        app.RecordedUpdaterDirectory = ResidualScanService.ReadUpdaterDirectory(app);
        Check(app.RecordedUpdaterDirectory == "other-name-updater", "Pre-uninstall configuration identifies a differently named updater cache.");
        File.WriteAllText(config, "updaterCacheDirName: ../other-name-updater");
        Check(ResidualScanService.ReadUpdaterDirectory(app) == null, "Cache configuration cannot point outside LocalAppData.");
        File.WriteAllText(config, "updaterCacheDirName: other-name-updater");
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False");
        connection.Open();
        var db = new DatabaseService(connection);
        var op = Guid.NewGuid().ToString("N");
        bool availableBeforeLaunch = false;
        var (id, _) = UninstallAttemptHistory.RunAsync(db, app, op, null, () =>
        {
            var pending = db.GetHistory().Single(record => record.OperationId == op);
            availableBeforeLaunch = pending.Outcome == "AttemptPending" && pending.ResidualIdentity.Contains("other-name-updater");
            return Task.FromResult(new UninstallService.UninstallResult(true, 0, VerificationStatus.VerifiedRemoved, "", ""));
        }, () => UninstallOperationState.Completed, default).GetAwaiter().GetResult();
        Check(availableBeforeLaunch && ResidualHistoryIdentity.TryRestore(db.GetRecord(id)!, out var saved, false) &&
            saved!.RecordedUpdaterDirectory == "other-name-updater", "SQLite records evidence before dispatch and retains it on completion.");
        File.Delete(config);
        Directory.Delete(resources);
        var history = new UninstallRecord { AppId = app.Id, AppName = app.Name, Success = true, Outcome = "Succeeded", ResidualIdentity = ResidualHistoryIdentity.Capture(app) };
        Check(ResidualHistoryIdentity.TryRestore(history, out var restored, false) && restored?.RecordedUpdaterDirectory == "other-name-updater" && ResidualScanService.DiscoveryRoot(restored) == folder, "History retains evidence when InstallLocation was empty.");
        app.UninstallString = Path.Combine(root, "uninstall.exe");
        Check(ResidualScanService.DiscoveryRoot(app) == "", "Conflicting paths do not infer ownership.");
        var exe = Path.Combine(folder, "Fixture.exe");
        var handler = ResidualScanService.ShellHandler("test", "\"" + exe + "\" \"%1\"", exe);
        Check(handler.EvidenceClass == ResidualEvidenceClass.Probable && !handler.CanClean, "Protocol command and identity corroborate a review-only association.");
        Check(ResidualScanService.ShellHandler("test", "other.exe", exe).EvidenceClass == ResidualEvidenceClass.Uncertain, "Name-only protocol stays uncertain.");
        Check(ResidualScanService.IdentityToken("com.fixture.app", ["Fixture"]) && !ResidualScanService.IdentityToken("fixturePlus", ["Fixture"]), "Usage history matches complete tokens.");
        Check(ResidualScanService.MatchesProductMetadata(app, "Fixture", "Test Publisher") && !ResidualScanService.MatchesProductMetadata(app, "Fixture", "Other"), "Cached binary requires matching publisher and product.");
        Directory.CreateDirectory(Path.Combine(folder, "Cache"));
        File.WriteAllText(Path.Combine(folder, "one"), "1");
        File.WriteAllText(Path.Combine(folder, "Cache", "two"), "22");
        var item = new ResidualItem { Path = folder };
        ResidualScanService.MeasureContents(item, default);
        Check(item.ContainedFolders == 1 && item.ContainedFiles == 2 && item.SizeBytes == 3 && !item.CountIncomplete && !item.CanClean, "Counts distinguish files and subfolders without granting deletion.");
        ResidualScanService.MeasureContents(item, default, 1);
        Check(item.CountIncomplete, "A capped scan shows a lower bound.");
        // Exercise the shipping delete/quarantine/restore path against only a unique synthetic LocalAppData fixture.
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var fixtureName = "U77ResidualFixture" + Guid.NewGuid().ToString("N");
        var dataRoot = Path.Combine(local, fixtureName);
        var secondName = fixtureName + "Second";
        var secondRoot = Path.Combine(local, secondName);
        var appDataQuarantine = Path.Combine(root, "appdata-quarantine");
        Directory.CreateDirectory(dataRoot); Directory.CreateDirectory(secondRoot);
        var dataFile = Path.Combine(dataRoot, "settings.json");
        var secondFile = Path.Combine(secondRoot, "state.json");
        File.WriteAllText(dataFile, "synthetic app preferences"); File.WriteAllText(secondFile, "synthetic second app state");
        InstalledApp SyntheticApp(string name, string path) => new()
        {
            Name = name, Publisher = "Uninstaller 77 Synthetic Test Publisher", Id = Guid.NewGuid().ToString("N"),
            RegistryKeyPath = @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\U77Synthetic_" + Guid.NewGuid().ToString("N"),
            DisplayIcon = Path.Combine(path, name + ".exe") + ",0",
            UninstallString = "\"" + Path.Combine(path, "uninstall.exe") + "\" /S"
        };
        var syntheticApp = SyntheticApp(fixtureName, dataRoot);
        File.WriteAllText(Path.Combine(dataRoot, fixtureName + ".exe"), "synthetic product executable");
        File.WriteAllText(Path.Combine(dataRoot, "uninstall.exe"), "synthetic uninstaller executable");
        syntheticApp.InstallLocation = "\"" + dataRoot + "\"";
        Check(syntheticApp.InstallLocation == dataRoot,
            "Quoted Registry install locations normalize to a usable path without changing command fields.");
        syntheticApp.InstallLocation = "";
        Check(ResidualScanService.DiscoveryRoot(syntheticApp) == dataRoot,
            "Synthetic discovery identity resolves to the app-data fixture folder.");
        var secondApp = SyntheticApp(secondName, secondRoot);
        var appQueue = new[] { syntheticApp, secondApp };
        var conflict = SyntheticApp(fixtureName + "Other", dataRoot);
        Check(ResidualScanService.IsEligibleResidualDataRoot(dataRoot, syntheticApp, appQueue) &&
            ResidualScanService.IsEligibleResidualDataRoot(secondRoot, secondApp, appQueue) &&
            !ResidualScanService.IsEligibleResidualDataRoot(dataRoot, syntheticApp, [.. appQueue, conflict]),
            "Independent synthetic apps retain manual eligibility while another app's claim blocks shared data");
        syntheticApp.InstallLocation = dataRoot;
        Check(ResidualScanService.CanReviewPermanentFiles(syntheticApp, appQueue),
            "An AppData installation root is eligible only when both registered executable paths point inside it.");
        var movedUninstaller = syntheticApp.UninstallString;
        syntheticApp.UninstallString = "\"" + Path.Combine(root, "different", "uninstall.exe") + "\"";
        Check(!ResidualScanService.CanReviewPermanentFiles(syntheticApp, appQueue),
            "A single registered path inside AppData cannot authorize the installation root.");
        syntheticApp.UninstallString = movedUninstaller;
        var (historyId, _) = UninstallAttemptHistory.RunAsync(db, syntheticApp, Guid.NewGuid().ToString("N"), null,
            () => Task.FromResult(new UninstallService.UninstallResult(true, 0, VerificationStatus.VerifiedRemoved, "", "")),
            () => UninstallOperationState.Completed, default).GetAwaiter().GetResult();
        var scanner = new ResidualScanService();
        IReadOnlyList<ResidualItem> Review(InstalledApp target)
        {
            var scan = scanner.ScanResidualsAsync(target).GetAwaiter().GetResult();
            Check(scan.Completed, "Synthetic residual discovery completed.");
            return ResidualScanService.ToPermanentReview(target, scan, [target]);
        }
        var dataReview = Review(syntheticApp).Single(row => row.Path == dataFile);
        Check(!dataReview.IsSelected && dataReview.CanClean, "Discovery and ownership create a manual application-data selection.");
        var recordedInstallLocation = syntheticApp.InstallLocation;
        syntheticApp.InstallLocation = "";
        var cancellationScan = scanner.ScanResidualsAsync(syntheticApp).Result;
        var reviewThread = Environment.CurrentManagedThreadId;
        using (var stop = new CancellationTokenSource())
        {
            bool progressOnWorker = false;
            try
            {
                ResidualScanService.PreparePermanentReviewAsync(syntheticApp, cancellationScan, [syntheticApp],
                    reportProgress: files => { progressOnWorker = files >= 1 && Environment.CurrentManagedThreadId != reviewThread; stop.Cancel(); },
                    stop: stop.Token).GetAwaiter().GetResult();
                throw new InvalidOperationException("A cancelled snapshot was published.");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            Check(progressOnWorker && File.Exists(dataFile), "Review fingerprints run off the calling STA and cancellation prevents publication.");
        }
        syntheticApp.InstallLocation = recordedInstallLocation;
        dataReview.IsSelected = true;
        var installed = SyntheticApp("Fixture", folder);
        installed.InstallLocation = folder;
        File.WriteAllText(Path.Combine(folder, "Fixture.exe"), "synthetic product executable");
        File.WriteAllText(Path.Combine(folder, "uninstall.exe"), "synthetic uninstaller executable");
        var installRow = Review(installed).Single(row => row.Path == Path.Combine(folder, "one"));
        installRow.IsSelected = true;
        var installedClean = ResidualScanService.DeleteReviewedFilesAsync(installed, [installed], [installRow], appDataQuarantine).GetAwaiter().GetResult();
        Check(installedClean.Deleted == 1, "An install file selected through discovery passes the same execution policy.");
        Check(ResidualScanService.RestoreQuarantinedAsync(installedClean.Attempts.Single().BackupPath!, appDataQuarantine).Result.Success, "Restore the selected installation file.");
        Directory.CreateDirectory(appDataQuarantine);
        var cleaned = ResidualScanService.DeleteReviewedFilesAsync(syntheticApp, [syntheticApp], [dataReview],
            quarantineRootOverride: appDataQuarantine).GetAwaiter().GetResult();
        var receipt = cleaned.Attempts.Single().BackupPath;
        Check(cleaned.Deleted == 1 && !File.Exists(dataFile) && receipt is not null && File.Exists(receipt),
            "Selecting a probable synthetic app-data file runs the real cleanup action through quarantine");
        var prior = db.GetRecord(historyId)!;
        using (var trigger = connection.CreateCommand())
        {
            trigger.CommandText = "CREATE TRIGGER FailAudit AFTER UPDATE OF Notes ON UninstallHistory BEGIN SELECT RAISE(ABORT, 'synthetic audit failure'); END;";
            trigger.ExecuteNonQuery();
            try
            {
                db.AddResidualCleanupResult(historyId, "ResidualPermanent:Completed", cleaned.Deleted, cleaned.Bytes, receipt!);
                throw new InvalidOperationException("Fault injection did not reach the audit write.");
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode == 19) { }
            var failed = db.GetRecord(historyId)!;
            Check(failed.CleanedItemsCount == prior.CleanedItemsCount && failed.CleanedSizeBytes == prior.CleanedSizeBytes &&
                failed.ResidualStatus == prior.ResidualStatus && failed.Notes == prior.Notes && File.Exists(receipt),
                "Failed SQLite write rolls back counters, status and notes while retaining the receipt.");
            Check(ResidualScanService.RestoreQuarantinedAsync(receipt!, appDataQuarantine).Result.Success &&
                File.ReadAllText(dataFile) == "synthetic app preferences",
                "Restore succeeds while the History fault is still active.");
            var next = Review(syntheticApp).Single(i => i.Path == dataFile);
            next.IsSelected = true;
            cleaned = ResidualScanService.DeleteReviewedFilesAsync(syntheticApp, [syntheticApp], [next], appDataQuarantine).Result;
            receipt = cleaned.Attempts.Single().BackupPath;
            trigger.CommandText = "DROP TRIGGER FailAudit";
            trigger.ExecuteNonQuery();
        }
        db.AddResidualCleanupResult(historyId, "ResidualPermanent:Completed", cleaned.Deleted, cleaned.Bytes, receipt!);
        var recorded = db.GetRecord(historyId)!;
        Check(recorded.Notes.Contains(receipt!, StringComparison.Ordinal) && recorded.CleanedItemsCount == prior.CleanedItemsCount + 1 &&
            recorded.CleanedSizeBytes == prior.CleanedSizeBytes + cleaned.Bytes, "History commits the receipt and its counters together.");
        var restoredData = ResidualScanService.RestoreQuarantinedAsync(receipt!, appDataQuarantine).GetAwaiter().GetResult();
        Check(restoredData.Success && File.ReadAllText(dataFile) == "synthetic app preferences",
            "The production restore action restores the synthetic app-data file after cleanup");
        var sharedResult = ResidualScanService.DeleteReviewedFilesAsync(syntheticApp, [syntheticApp, conflict], [dataReview], appDataQuarantine).Result;
        Check(sharedResult.Deleted == 0 && sharedResult.Attempts.Single().BackupPath is null && File.Exists(dataFile),
            "A newly discovered owner invalidates a previously selected file.");

        var assembly = typeof(ResidualDiscoveryChecks).Assembly.Location;
        var metadata = System.Diagnostics.FileVersionInfo.GetVersionInfo(assembly);
        syntheticApp.Name = metadata.ProductName!;
        syntheticApp.Publisher = metadata.CompanyName!;
        var binary = Path.Combine(dataRoot, fixtureName + ".exe");
        File.Copy(assembly, binary, overwrite: true);
        var reviewedWithBinary = Review(syntheticApp).Single(i => i.Path == dataFile);
        reviewedWithBinary.IsSelected = true;
        File.Delete(binary);
        var stale = ResidualScanService.DeleteReviewedFilesAsync(syntheticApp, [syntheticApp], [reviewedWithBinary], appDataQuarantine).Result;
        Check(stale.Deleted == 0 && File.Exists(dataFile), "Losing a registered executable proof retains an unchanged file.");
        syntheticApp.Name = fixtureName;
        syntheticApp.InstallLocation = Path.Combine(folder, fixtureName);
        syntheticApp.RecordedUpdaterDirectory = secondName + "-updater";
        var unrelated = Review(syntheticApp).Single(i => i.Path == dataRoot);
        Check(!unrelated.CanClean && unrelated.EvidenceClass == ResidualEvidenceClass.Uncertain,
            "A cache configuration for another directory cannot promote a matching data-folder name.");
        File.Delete(dataFile); File.Delete(Path.Combine(dataRoot, "uninstall.exe")); File.Delete(secondFile);
        Directory.Delete(dataRoot); Directory.Delete(secondRoot); Directory.Delete(appDataQuarantine);
        var largeFile = Path.Combine(folder, "large.bin");
        using (var stream = File.Create(largeFile)) stream.SetLength(64L << 20);
        var largeRow = Review(installed).Single(i => i.Path == largeFile);
        largeRow.IsSelected = true;
        var largeCleanup = ResidualScanService.DeleteReviewedFilesAsync(installed, [installed], [largeRow], appDataQuarantine).Result;
        var allocated = GC.GetTotalAllocatedBytes(true);
        var recovered = ResidualScanService.RestoreQuarantinedAsync(largeCleanup.Attempts.Single().BackupPath!, appDataQuarantine).Result;
        var delta = GC.GetTotalAllocatedBytes(true) - allocated;
        Check(recovered.Success && new FileInfo(largeFile).Length == largeRow.SizeBytes && delta < (8L << 20),
            $"64 MiB file restored with {delta} bytes of managed allocation.");
        File.Delete(largeFile);
        Directory.Delete(appDataQuarantine);
        // Remove only the three entries created above and their empty fixture directories.
        File.Delete(Path.Combine(folder, "Fixture.exe")); File.Delete(Path.Combine(folder, "uninstall.exe"));
        File.Delete(Path.Combine(folder, "one")); File.Delete(Path.Combine(folder, "Cache", "two"));
        Directory.Delete(Path.Combine(folder, "Cache")); Directory.Delete(folder); Directory.Delete(root);
        return 0;
    }
}
