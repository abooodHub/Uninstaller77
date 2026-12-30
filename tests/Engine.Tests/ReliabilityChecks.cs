using System.IO;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;
using WinUninstaller.Models;
using WinUninstaller.Services;

internal static class ReliabilityChecks
{
    internal static int Run()
    {
        var checks = 0;
        void Check(bool passed, string name)
        {
            if (!passed) throw new InvalidOperationException(name);
            Console.WriteLine("PASS " + name);
            checks++;
        }

        const string root = @"C:\Fixture\Product";
        const string registration = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\Fixture";
        var claims = new ResidualPathOwnership.Claim[]
        {
            new(root, false), new(root, true), new(@"C:\Fixture\Product-Other\bin\shared.dll", false),
            new(@"C:\Fixture\Library.X\app.dll", false), new(@"D:\", true), new(@"F:\File.exe", false)
        };
        var matches = ResidualPathOwnership.CreateReferenceIndex(claims);
        string[] roots = [root, @"c:\fixture\product\bin", @"C:\Fixture\Product-o", @"C:\Fixture\Product-Other", @"C:\Fixture\Library",
            @"C:\Fixture\Library.X", @"C:\", @"D:\test", @"D:\", @"F:\", @"F:\File.exe", @"G:\"];
        Check(roots.All(candidate => matches(candidate) == claims.Any(claim => claim.Overlaps(candidate))),
            "The ownership index preserves descendant, ancestor, sibling, volume and case boundaries");
        var candidate = new ResidualItem { CanClean = true, EvidenceClass = ResidualEvidenceClass.Confirmed };
        Check(ResidualScanService.AllowsReviewedMutation(candidate, true) && !ResidualScanService.AllowsReviewedMutation(candidate, false),
            "A fresh ownership failure blocks a previously confirmed candidate");
        candidate.EvidenceClass = ResidualEvidenceClass.Shared;
        Check(!ResidualScanService.AllowsReviewedMutation(candidate, true), "Shared evidence never becomes writable through a stale selection");
        candidate.EvidenceClass = ResidualEvidenceClass.Protected;
        Check(!ResidualScanService.AllowsReviewedMutation(candidate, true), "Protected evidence never becomes writable through a stale selection");
        var app = new InstalledApp { Name = "Fixture", Publisher = "Fixture Vendor", Id = registration, RegistryKeyPath = registration, RegistrationGeneration = 3 };
        var allowed = ResidualRuleEngine.Parse("""{"schemaVersion":1,"rules":[]}"""u8);
        var protectedRules = ResidualRuleEngine.Parse("""{"schemaVersion":1,"rules":[{"name":"Fixture","publisher":"Fixture Vendor","reviewOnly":true}]}"""u8);
        Check(allowed.Find(app) is null && protectedRules.Find(app)?.ReviewOnly == true &&
            protectedRules.Find(new() { Name = "Fixture", Publisher = "Different Vendor" }) is null,
            "A rule update applies to its exact product and publisher");

        var values = new BrokenRegistrationReview.StoredValue[]
        {
            new("DisplayName", RegistryValueKind.String, "Fixture"), new("EstimatedSize", RegistryValueKind.DWord, "1024"),
            new("InstallLocation", RegistryValueKind.String, root), new("Publisher", RegistryValueKind.String, "Fixture Vendor"),
            new("UninstallString", RegistryValueKind.String, root + "\\uninstall.exe")
        };
        Check(BrokenRegistrationReview.ValidateValues(registration, root, values, _ => true, out var missingExe) && missingExe == values[^1].Data,
            "Forced review accepts a leaf whose exact root and executable are absent");
        Check(!BrokenRegistrationReview.ValidateValues(registration, root, values, path => path != root, out _) &&
            !BrokenRegistrationReview.ValidateValues(registration, root, values, path => path == root, out _),
            "A reappearing root or executable refuses an old forced review");
        Check(!BrokenRegistrationReview.ValidateValues(registration, root, [.. values, new("SystemComponent", RegistryValueKind.DWord, "1")], _ => true, out _) &&
            !BrokenRegistrationReview.ValidateValues(registration, root, [.. values, new("DisplayIcon", RegistryValueKind.String, @"C:\Other\healthy.exe")], _ => true, out _),
            "Forced review rejects system components and executables referenced outside the absent root");
        var evidence = new BrokenRegistrationReview.Evidence(registration, root, missingExe, 3, 3, BrokenRegistrationReview.Fingerprint(values));
        var bytes = BrokenRegistrationReview.ExportBytes(registration, values);
        var receipt = new BrokenRegistrationReview.Receipt(1, evidence, values, Convert.ToHexString(SHA256.HashData(bytes)));
        using var export = new MemoryStream(bytes);
        using var altered = new MemoryStream([.. bytes[..^2], 0, 0]);
        Check(BrokenRegistrationReview.CanRestore(receipt, export, UninstallRegistration.Presence.Absent, false) &&
            !BrokenRegistrationReview.CanRestore(receipt, altered, UninstallRegistration.Presence.Absent, false),
            "Restoration requires the complete matching export bytes");
        var modifiedValues = values.Select(value => value.Name == "EstimatedSize" ? value with { Data = "1025" } : value).ToArray();
        export.Position = 0;
        Check(!BrokenRegistrationReview.MatchesBackup(receipt with { Values = modifiedValues }, export) &&
            !BrokenRegistrationReview.CanRestore(receipt, export, UninstallRegistration.Presence.Present, false) &&
            !BrokenRegistrationReview.CanRestore(receipt, export, UninstallRegistration.Presence.Absent, true),
            "A changed receipt or occupied or shared restore target is refused");

        var now = DateTimeOffset.UtcNow.AddHours(-2);
        var attempt = new QueueJournalItem("attempt", app, UninstallOperationState.Failed, now, now, ExitCode: 3010, FailureCode: "RestartPending", RegistrationGeneration: 3);
        var waiting = new QueueJournalItem("waiting", app, UninstallOperationState.Cancelled, null, now, "Not started.", RegistrationGeneration: 3);
        var calls = 0;
        UninstallRegistration.Observation Observe(string _) { calls++; return new(UninstallRegistration.Presence.Absent); }
        Check(QueueReviewVerifier.ObserveAfterRestart(attempt, now, Observe, _ => null).State == "NotChecked" && calls == 0,
            "An equal or earlier boot does not check or prepare a restart-pending item");
        Check(QueueReviewVerifier.ObserveAfterRestart(attempt, now.AddMinutes(1), Observe, _ => null).State == "Absent" && calls == 1 && attempt.State == UninstallOperationState.Failed,
            "A later boot and missing registration do not rewrite the original attempt outcome");
        Check(QueueReviewVerifier.SelectRemaining([waiting], [app]).SetEquals([registration]) &&
            QueueReviewVerifier.SelectRemaining([attempt, waiting], [app]).Count == 0 && QueueReviewVerifier.SelectRemaining([waiting, waiting], [app]).Count == 0,
            "Recovery permits one untouched item and rejects duplicate or previously attempted registrations");
        app.RegistrationGeneration = 4;
        Check(QueueReviewVerifier.SelectRemaining([waiting], [app]).Count == 0, "A changed registration generation requires a fresh review");

        var originalLifetime = new ProcessTreeCompletionTracker.ProcessLifetime(now);
        var reusedPidLifetime = new ProcessTreeCompletionTracker.ProcessLifetime(now.AddMilliseconds(1));
        Check(ProcessTreeCompletionTracker.IsSameLifetime(originalLifetime, originalLifetime) &&
            !ProcessTreeCompletionTracker.IsSameLifetime(originalLifetime, reusedPidLifetime),
            "A reused PID with a different start lifetime is rejected without starting a process");

        var unverifiableRoot = new InstallationProcessEvidence();
        unverifiableRoot.Root(40, null, "setup.exe", now, false, lifetimeVerified: false);
        Check(unverifiableRoot.Processes.Single().Confidence == "Low",
            "A root without a verified start lifetime is review-only evidence");

        using var memory = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Guid.NewGuid().ToString("N"), Mode = SqliteOpenMode.Memory,
            Cache = SqliteCacheMode.Shared, Pooling = false
        }.ToString());
        memory.Open();
        var concurrentDb = new DatabaseService(memory);
        var writers = Enumerable.Range(0, 16).Select(index => Task.Run(() => concurrentDb.AddRecord(new UninstallRecord
        {
            AppId = "MemoryConcurrent_" + index, AppName = "Memory fixture " + index,
            OperationId = Guid.NewGuid().ToString("N"), Outcome = "Failed"
        }))).ToArray();
        Task.WhenAll(writers).GetAwaiter().GetResult();
        Check(concurrentDb.CountHistory() == 16,
            "Concurrent SQLite history writers complete against shared memory with the configured busy timeout");

        var trace = new InstallationProcessEvidence();
        trace.Root(30, 3, "setup.exe", now, true);
        trace.Started(30, 3, "setup.exe", now.AddMilliseconds(1), 100);
        trace.Started(30, 3, "setup.exe", now.AddMilliseconds(2), 100);
        trace.Started(31, 30, "msiexec.exe", now.AddMilliseconds(3), 101);
        trace.Started(30, 3, "setup.exe", now.AddMilliseconds(4), 102);
        trace.Stopped(31, now.AddMilliseconds(7), 999);
        Check(trace.Processes.Length == 2 && trace.Attributed(30, now.AddMilliseconds(6)) is null &&
            trace.Attributed(31, now.AddMilliseconds(7)) is { Confidence: "High", Role: "Child" },
            "Duplicate starts are coalesced and PID reuse does not change a child or accept a stale kernel stop");
        Check(InstallationTrace.CanCorroborate(true, false, false) && !InstallationTrace.CanCorroborate(false, false, false) &&
            !InstallationTrace.CanCorroborate(true, true, false) && !InstallationTrace.CanCorroborate(true, false, true),
            "Lost, undrained or truncated ETW data cannot corroborate any snapshot");
        var observation = new InstallationChange("File", "Created", root, now.AddSeconds(1), "After", After: "hash");
        var write = new InstallationChange("FileEvent", "Written", root, now, "During", "ProcessObserved", Confidence: "High",
            Evidence: "EtwFileOperation", ProcessId: 31, ProcessStartedAt: now, OperationCompletedAt: now.AddSeconds(2));
        Check(InstallationRecorder.Corroborate(observation, [write]) == observation,
            "A write completed after the final observation is not used as evidence");
        Check(SoftwareHealthScan.IsPossibleSetupFile("Vendor Setup.exe") && SoftwareHealthScan.IsPossibleSetupFile("VendorInstaller.exe") &&
            !SoftwareHealthScan.IsPossibleSetupFile("VendorUninstaller.exe") && !SoftwareHealthScan.IsPossibleSetupFile("unins000.exe"),
            "The installer scan does not list common uninstaller filenames as setup packages");

        Console.WriteLine($"RESULT {checks} passed / 0 failed; simulated inputs only");
        return 0;
    }
}
