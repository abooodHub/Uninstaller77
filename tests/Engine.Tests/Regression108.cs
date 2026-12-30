using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using WinUninstaller.Models;
using WinUninstaller.Services;

internal static class Regression108
{
    internal static async Task<int> RunAsync()
    {
        var count = 0;
        void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException(name);
            Console.WriteLine("PASS " + name);
            count++;
        }

        Check(UninstallerProcess.IsCompleteJobList(2, 2, 128), "C01 complete job membership");
        Check(!UninstallerProcess.IsCompleteJobList(3, 2, 128), "C01 partial membership cannot authenticate a browser handoff");
        Check(!UninstallerProcess.IsCompleteJobList(129, 129, 128), "C01 out-of-buffer membership rejected");
        Check(!UninstallerProcess.IsCompleteJobList(-1, -1, 128), "C01 invalid count rejected");

        var terminations = 0;
        try
        {
            UninstallerProcess.PrepareSuspended<MemoryStream>(() => throw new IOException("open"), _ => throw new Exception(), () => terminations++);
            throw new InvalidOperationException("Expected open failure");
        }
        catch (IOException ex) when (ex.Message == "open") { }
        Check(terminations == 1, "H02 failure to acquire child rolls back a suspended launch");
        using var handle = new MemoryStream();
        try
        {
            UninstallerProcess.PrepareSuspended(() => handle, _ => throw new IOException("resume"), () => terminations++);
            throw new InvalidOperationException("Expected resume failure");
        }
        catch (IOException ex) when (ex.Message == "resume") { }
        Check(!handle.CanRead && terminations == 2, "H02 pre-resume failure releases the managed handle");
        using var ready = UninstallerProcess.PrepareSuspended(() => new MemoryStream(), _ => { }, () => terminations++);
        Check(ready.CanRead && terminations == 2, "H02 ownership transfers only on successful launch");

        var engineLock = (SemaphoreSlim)typeof(UninstallService).GetField("_lock",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        await engineLock.WaitAsync();
        try
        {
            var recheck = await new UninstallService().RetryVerificationAsync(new()).WaitAsync(TimeSpan.FromSeconds(1));
            Check(!recheck.Success && recheck.FailureCode == "NeedsUserAttention" && !recheck.ExitObserved,
                "M18 busy read-only verification returns without overlapping or waiting indefinitely");
        }
        finally { engineLock.Release(); }

        var busy = UninstallService.CancelledMsiRetry();
        Check(!busy.Success && busy.ExitObserved && busy.ExitCode == 1618 && busy.FailureCode == "Cancelled",
            "H03 cancel retains evidence from the first MSI and does not report success");
        Check(UninstallService.CanAcknowledgeBoundary(false, true, true, null) &&
            !UninstallService.CanFinalizeObservedProcess(false, true, true, null), "H04 empty tracked job may be retired but cannot prove success");
        Check(!UninstallService.CanAcknowledgeBoundary(false, true, false, 0) &&
            !UninstallService.CanAcknowledgeBoundary(false, false, true, null), "H04 active or untrusted job keeps the barrier");
        Check(UninstallService.InterpretCompletedProcessResult(3010, VerificationStatus.VerifiedRemoved, true).Success &&
            !UninstallService.InterpretCompletedProcessResult(3010, VerificationStatus.StillPresent, true).Success &&
            !UninstallService.InterpretCompletedProcessResult(1603, VerificationStatus.VerifiedRemoved, true).Success,
            "H20 restart requires verification and MSI failure stays failed");

        foreach (var (field, expected) in new[] { ("x86","32-bit"), ("X64","64-bit"), ("arm","ARM"), ("arm64","ARM64"), ("neutral","Neutral"), ("future","Unknown") })
            Check(RegistryDiscoveryService.PackageArchitecture($"Toolx64_1.0.0.0_{field}__123456789abcd") == expected, "H07 architecture field " + field);
        Check(RegistryDiscoveryService.PackageArchitecture("Toolx64") == "Unknown", "H07 malformed identity");
        var id = Guid.NewGuid().ToString("N");
        var other = id[..8] + (id[8] == 'a' ? "b" : "a") + id[9..];
        var date = new DateTimeOffset(2026, 11, 23, 1, 2, 3, TimeSpan.Zero);
        var names = new List<string>();
        var protection = new QueueProtectionService("", name =>
        {
            names.Add(name);
            return Task.FromResult(new ProtectionStep("Succeeded", RestoreSequence: 9));
        });
        await protection.PrepareAsync(id, date, [], true, () => false);
        await protection.PrepareAsync(other, date, [], true, () => false);
        Check(names.Count == 2 && names.Distinct().Count() == 2 && names.All(n => n.Length <= 64 &&
            Regex.IsMatch(n, QueueProtectionService.RestoreMarkerPattern)), "C02 full queue identity survives naming and recovery");
        Check(Regex.IsMatch("U77 20261122-150903 (1) abcdef12", QueueProtectionService.RestoreMarkerPattern) &&
            Regex.IsMatch("Uninstaller 77 2026-11-22 15:09:03 +03:00 (1) " + id, QueueProtectionService.RestoreMarkerPattern) &&
            !Regex.IsMatch(names[0] + "\n", QueueProtectionService.RestoreMarkerPattern), "C02 both historical marker formats recover; trailing data is rejected");

        var killed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receipt = QueueProtectionService.WaitForRestoreReceiptAsync(exit.Task, Task.FromResult("Created:2"), () => 0,
            () => killed.SetResult(), TimeSpan.Zero);
        await killed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(!receipt.IsCompleted, "H09 watchdog retains ownership until helper exit");
        exit.SetResult();
        Check((await receipt).Reason == "Unverified", "H09 late output cannot release an uncertain checkpoint");
        Check((await QueueProtectionService.WaitForRestoreReceiptAsync(Task.CompletedTask, Task.FromResult("Created:72"), () => 0,
            () => throw new InvalidOperationException(), TimeSpan.FromSeconds(1))).RestoreSequence == 72, "H09 ordinary verified receipt still works");

        foreach (var bad in new[] { "../other", " ", " " + id, Guid.NewGuid().ToString("D") })
        {
            // Invalid root is intentional. Even if validation regresses, IO cannot create anything.
            try
            {
                new InstallationJournal("\0").Save(new(bad, "", "", "", date, null, 0, 0, null, [], []));
                throw new InvalidOperationException("Invalid report accepted");
            }
            catch (InvalidDataException ex) when (ex.Message == "Invalid installation report identity.") { }
            Check(true, "H08 invalid journal identity rejected ahead of any IO");
            var result = await new MsixDeploymentService().RemoveAsync(bad, new InstalledApp { Id = "InvalidPackage" },
                TimeSpan.Zero, null!, null, null, default);
            Check(result.FailureCode == "InvalidOperationId" && !result.ExitObserved, "H21 invalid correlation ID rejected before worker construction");
        }
        var versions = new SoftwareHealthScan.Check("outdated");
        InstalledApp VersionOf(string? value) => new() { Name = "Example", Publisher = "Owner", Version = value! };
        SoftwareHealthScan.ParallelVersions(versions, [VersionOf(null), VersionOf("1.0"), VersionOf("2.0")], default);
        Check(versions.Finish() is { State: "Findings", Count: 1, Checked: 2 }, "C03/H10 absent version skipped, older version is a finding");
        var clear = new SoftwareHealthScan.Check("outdated");
        SoftwareHealthScan.ParallelVersions(clear, [VersionOf("2.0")], default);
        Check(clear.Finish().State == "Clear", "H10 no conflicting versions");
        versions.State = "Partial";
        Check(versions.Finish() is { State: "Partial", Count: 1 }, "H10 partial retains discovered findings");
        var commands = new SoftwareHealthScan.Check("stubborn");
        SoftwareHealthScan.UninstallCommands(commands, [new() { Source = "Registry", RegistryKeyPath = "", Name = "Example",
            UninstallString = null!, QuietUninstallString = null! }], default);
        Check(commands.Finish() is { State: "Findings", Findings: [{ Reason: "MissingUninstallCommand" }] },
            "H11 absent commands retain the actionable reason");

        foreach (var (alias, hive) in new[] { ("HKCU", "HKEY_CURRENT_USER"), ("HKEY_CURRENT_USER","HKEY_CURRENT_USER"),
            ("HKLM","HKEY_LOCAL_MACHINE"), ("HKEY_LOCAL_MACHINE","HKEY_LOCAL_MACHINE"), ("HKCR","HKEY_LOCAL_MACHINE") })
        {
            var bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(
                $"Windows Registry Editor Version 5.00\r\n\r\n[{hive}\\Software\\Example]\r\n")).ToArray();
            using var stream = new MemoryStream(bytes);
            Check(QueueProtectionService.HasExpectedExportHeader(stream, alias + @"\Software\Example") == (alias != "HKCR"), "H22 exact hive and subkey " + alias);
            stream.Position = 0;
            Check(!QueueProtectionService.HasExpectedExportHeader(stream, alias + @"\Software\Other"), "H22 rejects unrelated backup " + alias);
        }

        var faulted = await WinUninstaller.ViewModels.AppListViewModel.ObserveQueueScanAsync(
            () => Task.FromException<ResidualScanResult>(new IOException("scanner failed")), true);
        Check(faulted is { State: ResidualScanState.Failed, Deep: true, Error: "scanner failed" } && faulted.Items.Count == 0,
            "H31 an individual scanner exception has a terminal result");
        var cancelled = await WinUninstaller.ViewModels.AppListViewModel.ObserveQueueScanAsync(
            () => Task.FromCanceled<ResidualScanResult>(new CancellationToken(true)), false);
        Check(cancelled.State == ResidualScanState.Cancelled && !cancelled.Completed, "H31 cancellation is separate from failure");
        var noResult = await WinUninstaller.ViewModels.AppListViewModel.ObserveQueueScanAsync(() => Task.FromResult<ResidualScanResult>(null!), false);
        Check(noResult.State == ResidualScanState.Failed, "H31 missing result cannot turn into an empty successful scan");
        var pixel = System.Windows.Media.Imaging.BitmapSource.Create(1, 1, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, new byte[] { 1, 2, 3, 255 }, 4);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(pixel));
        using var png = new MemoryStream();
        encoder.Save(png);
        png.Position = 0;
        var bitmap = IconExtractionService.DecodeBitmap(png);
        png.Dispose();
        var pixels = await Task.Run(() =>
        {
            var data = new byte[4];
            bitmap.CopyPixels(data, 4, 0);
            return data;
        });
        Check(bitmap.IsFrozen && bitmap.PixelWidth == 1 && pixels[0] == 1, "H25/H30 frozen icon is readable on another thread after its stream closes");

        var former = new InstalledApp { RegistryKeyPath = "old", InstallLocation = @"C:\Applications\Example" };
        var conflict = new InstalledApp { RegistryKeyPath = "new", InstallLocation = @"C:\Applications\Example\shared" };
        Check(!new RegistryResidualCleanupService.OwnershipInventory([], false).Allows(former, "target"), "H27 incomplete inventory never authorizes cleanup");
        Check(!new RegistryResidualCleanupService.OwnershipInventory([conflict], true).Allows(former, "target"), "H27 nested owner blocks cleanup");
        Check(new RegistryResidualCleanupService.OwnershipInventory([], true).Allows(former, "target"), "H27 complete empty inventory has no conflicting owners");

        using var database = new SqliteConnection($"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False");
        database.Open();
        var db = new DatabaseService(database);
        for (var i = 0; i < 64; i++) db.SetSetting("pref", i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Check(db.GetSetting("pref") == "63", "H23 repeated SQLite commands preserve latest data");
        try { db.SetSetting("", "x"); throw new InvalidOperationException("Invalid setting accepted"); }
        catch (ArgumentException) { }
        Check(db.GetSetting("pref") == "63", "invalid setting cannot corrupt valid setting");
        Console.WriteLine($"RESULT {count} passed");
        return 0;
    }
}
