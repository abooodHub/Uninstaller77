using System.IO;
using WinUninstaller.Models;
using WinUninstaller.Services;

internal static class SoftwareHealthChecks
{
    internal static int Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "Uninstaller77_HealthPolicy_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var package = Path.Combine(root, "owned.msi");
        File.WriteAllText(package, "owned test marker, not an installer");
        File.WriteAllText(Path.Combine(root, "owned.exe"), "test marker");
        var apps = new InstalledApp[]
        {
            new() { Name = "Owned App", Version = "1.2.0", Publisher = "Owned Vendor", UninstallString = Path.Combine(root, "missing.exe") },
            new() { Name = "owned app", Version = "2.0.0", Publisher = "owned vendor", IsRemovalBlocked = true },
            new() { Name = "Owned App", Version = "0.1.0", Publisher = "Other Vendor", IsRemovalBlocked = true },
            new() { Name = "Owned Utility", Version = "1.2", Publisher = "Other Vendor", IsRemovalBlocked = true },
            new() { Name = "Owned Utility", Version = "1.2.0.0", Publisher = "Other Vendor", IsRemovalBlocked = true },
        };
        var results = new Dictionary<string, SoftwareHealthScan.Result>(StringComparer.Ordinal);
        SoftwareHealthScan.Scan(new(apps, Available: true, Complete: true), _ => [], root,
            result => results.Add(result.Key, result), CancellationToken.None);
        Check(results.Count == 9, "Software Health emits all nine section results");
        Check(results["outdated"] is { State: "Findings", Findings: [{ Reason: "ParallelVersion", Evidence: "1.2.0 → 2.0.0" }] },
            "Version comparison uses exact product and publisher, normalizes zero components and retains local-only coverage");
        Check(results["stubborn"] is { Checked: 1, Findings: [{ Reason: "MissingExecutable" }] },
            "Uninstall validation reports the missing executable and excludes protected registrations");
        Check(results["packages"] is { Checked: 2, Findings: [{ Reason: "InstallerPackage" }] } && File.Exists(package),
            "Installer scan inventories the selected folder without using observed files as actions");
        Check(results["leftovers"].State == "NoHistory", "Missing history does not become a clean leftover scan");
        Check(ResidualRuleEngine.Classify(ConfidenceLevel.High) == ResidualEvidenceClass.Confirmed &&
            ResidualRuleEngine.Classify(ConfidenceLevel.High, shared: true) == ResidualEvidenceClass.Shared &&
            ResidualRuleEngine.Classify(ConfidenceLevel.High, shared: true, protectedItem: true) == ResidualEvidenceClass.Protected &&
            ResidualRuleEngine.Classify(ConfidenceLevel.Low) == ResidualEvidenceClass.Uncertain,
            "Shared and protected findings take precedence over strong confidence");
        var rules = ResidualRuleEngine.Resolve(new() { Name = "Microsoft Visual Studio Code (User)", Publisher = "Microsoft Corporation" });
        var otherPublisher = ResidualRuleEngine.Resolve(new() { Name = "Microsoft Visual Studio Code (User)", Publisher = "Other" });
        Check(rules.Complete && rules.Shipped?.FolderAliases is ["Code"] && otherPublisher.Shipped is null,
            "Shipped residual rules match an exact product and publisher identity");
        Check(RejectRule("""{"schemaVersion":2,"rules":[]}"""u8) &&
            RejectRule("""{"schemaVersion":1,"rules":[{"name":"Owned","publisher":"Vendor","folderAliases":["../escape"]}]}"""u8) &&
            RejectRule("""{"schemaVersion":1,"rules":[{"name":"Owned","publisher":"Vendor","registryAliases":["NUL.txt"]}]}"""u8) &&
            RejectRule("""{"schemaVersion":1,"rules":[{"name":"Owned","publisher":"Vendor"},{"name":"owned","publisher":"vendor"}]}"""u8),
            "Residual rule validation rejects unknown schemas, traversal, reserved devices and duplicate identities");

        var db = new DatabaseService(Path.Combine(root, "history.db"));
        db.AddRecord(new() { AppId = "OwnedEarlier", AppName = "Owned earlier", Success = true, Outcome = "Succeeded", ResidualIdentity = "{}" });
        db.AddRecord(new() { AppId = "OwnedFailure", AppName = "Owned latest failure", Outcome = "Failed", ResidualIdentity = "{}" });
        db.AddRecord(new() { AppId = "TestApp_Owned", AppName = "Test row", Success = true, Outcome = "Succeeded", ResidualIdentity = "{}" });
        Check(db.GetResidualHistoryPage(1) is [{ AppId: "OwnedEarlier" }],
            "Later failures and test rows do not crowd verified residual candidates out of the history window");

        using var cancel = new CancellationTokenSource();
        var completed = new List<string>();
        try
        {
            SoftwareHealthScan.Scan(new(apps, Available: true, Complete: true), _ => [], null, result =>
            {
                completed.Add(result.Key);
                cancel.Cancel();
            }, cancel.Token);
            throw new InvalidOperationException("Software Health ignored cancellation.");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        Check(completed is ["leftovers"], "Cancellation stops remaining section scans");

        const string formerRoot = @"C:\U77OwnedApps\Test App";
        Check(ResidualScanService.RegisteredExecutableUnder("\"" + formerRoot + "\\Service.exe\" --service", formerRoot) &&
            ResidualScanService.RegisteredExecutableUnder(formerRoot + "\\Service.exe --service", formerRoot) &&
            !ResidualScanService.RegisteredExecutableUnder("C:\\Windows\\System32\\sc.exe start \"" + formerRoot + "\\Service.exe\"", formerRoot) &&
            !ResidualScanService.RegisteredExecutableUnder("\"" + formerRoot + " Extra\\Service.exe\"", formerRoot) &&
            !ResidualScanService.RegisteredExecutableUnder("\"" + formerRoot + "\\..\\Other.exe\"", formerRoot),
            "Residual references match the canonical executable and reject argument, sibling and traversal matches");
        return 0;
    }

    private static void Check(bool passed, string name)
    {
        if (!passed) throw new InvalidOperationException("FAIL " + name);
        Console.WriteLine("PASS " + name);
    }

    private static bool RejectRule(ReadOnlySpan<byte> json)
    {
        try { _ = ResidualRuleEngine.Parse(json); return false; }
        catch (InvalidDataException) { return true; }
    }
}
