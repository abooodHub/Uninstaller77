using System.IO;
using System.Text;
using System.Xml;
using WinUninstaller.Services;

internal static class InstallationAttributionChecks
{
    internal static int Run()
    {
        var productRoot = @"C:\Program Files\Owned";
        WinUninstaller.Models.InstalledApp Product(string version, string name = "Owned") => new()
        {
            Name = name, Publisher = "Publisher", Version = version, InstallLocation = productRoot,
            RegistryKeyPath = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Owned"
        };
        Check(InstallationRecorder.ClassifyRegistration(productRoot, [Product("1")], [Product("2")], null) == "VersionChanged",
            "An exact existing registration with a different version is classified as changed.");
        Check(InstallationRecorder.ClassifyRegistration(productRoot, [Product("1")], [Product("1")], null) == "ExistingRegistration",
            "An unchanged registration does not prove a repair.");
        Check(InstallationRecorder.ClassifyRegistration(productRoot, [Product("1")], [Product("2", "Other")], null) == "Unresolved",
            "A changed product identity is not attributed as an update.");
        var started = DateTimeOffset.UtcNow;
        var tree = new InstallationProcessEvidence();
        tree.Root(10, 1, "setup.exe", started, suspended: true);
        tree.Started(10, 1, "setup.exe", started, 0);
        tree.Started(20, 10, "child.exe", started.AddMilliseconds(10), 1);
        tree.Started(30, 20, "grandchild.exe", started.AddMilliseconds(20), 2);
        tree.Started(40, 1, "unrelated.exe", started.AddMilliseconds(30), 3);
        Check(tree.Processes.Length == 3 && tree.Attributed(30, started.AddSeconds(1))?.Pid == 30 &&
            tree.Attributed(40, started.AddSeconds(1)) is null, "Root, descendant and concurrent process identity");
        tree.Stopped(10, started.AddSeconds(1));
        tree.Started(50, 30, "after-root.exe", started.AddSeconds(2), 4);
        Check(tree.Processes.Any(process => process.Pid == 10 && process.ExitedAt is not null) &&
            tree.Attributed(50, started.AddSeconds(2)) is not null, "A living descendant continues after its root exits");
        tree.Started(20, 1, "reused.exe", started.AddSeconds(3), 5);
        tree.Started(60, 20, "unrelated-descendant.exe", started.AddSeconds(4), 6);
        Check(tree.Attributed(20, started.AddSeconds(3)) is null && tree.Attributed(60, started.AddSeconds(4)) is null,
            "PID reuse does not inherit the prior installer's identity");

        var reordered = new InstallationProcessEvidence();
        reordered.Root(77, 1, @"C:\Owned\setup.exe", started, suspended: true);
        reordered.Started(77, 1, "SETUP.EXE", started.AddMilliseconds(-2), 123);
        reordered.Stopped(77, started.AddSeconds(1), 999);
        reordered.Started(78, 77, "child.exe", started.AddSeconds(2), 456);
        Check(reordered.HasActiveChildren && reordered.ExitedCount == 0,
            "Root start timestamp skew still binds its kernel key and rejects a stale stop");
        reordered.Stopped(77, started.AddSeconds(3), 123);
        Check(reordered.HasActiveChildren && reordered.ExitedCount == 1, "Known children remain active after the verified root exits");

        var root = @"C:\Program Files\Owned";
        var path = Path.Combine(root, "app.bin");
        var observation = new InstallationChange("File", "Created", path, started.AddSeconds(4), "After", After: "digest");
        var writer = new InstallationChange("FileEvent", "Written", path, started.AddMilliseconds(40), "During", "ProcessObserved",
            Confidence: "High", Evidence: "EtwFileOperation", ProcessId: 30, ProcessStartedAt: started.AddMilliseconds(20),
            OperationCompletedAt: started.AddMilliseconds(50));
        Check(InstallationRecorder.Corroborate(observation, []) == observation && !InstallationJournal.CanReviewObservation(observation),
            "A snapshot alone cannot supply a process-backed leftover");
        var linked = InstallationRecorder.Corroborate(observation, [writer]);
        Check(InstallationJournal.CanReviewObservation(linked) && linked.Confidence == "Medium" &&
            linked.ProcessId == 30 && !InstallationJournal.CanReviewObservation(writer), "Corroboration accepts a completed write and only a final created item");
        Check(!InstallationJournal.CanReviewObservation(InstallationRecorder.Corroborate(observation, [writer with { Confidence = "Low" }])) &&
            !InstallationJournal.CanReviewObservation(InstallationRecorder.Corroborate(observation, [writer with { Path = path + ".other" }])),
            "Lost/low confidence and adjacent paths cannot corroborate a leftover");
        HashSet<(string Path, int View)> conflicts = [(path.ToUpperInvariant(), 0), (@"HKLM\SOFTWARE\VENDOR\PRODUCT", 32)];
        Check(InstallationRecorder.HasWriterConflict(observation, conflicts) &&
            !InstallationRecorder.HasWriterConflict(observation with { Path = path + ".other" }, conflicts) &&
            !InstallationRecorder.HasWriterConflict(observation with { Path = @"HKLM\Software\Vendor\Product", View = 64 }, conflicts),
            "Independent writers veto only the same case-insensitive path and Registry view");
        Check(InstallationTrace.NormalizeRegistry(@"\REGISTRY\MACHINE\SOFTWARE\WOW6432Node\Vendor\Product", null, true) ==
                (@"HKLM\SOFTWARE\Vendor\Product", 32) &&
            InstallationTrace.NormalizeRegistry(@"\REGISTRY\MACHINE\SOFTWARE\Vendor\Product", null, true) ==
                (@"HKLM\SOFTWARE\Vendor\Product", 64) &&
            InstallationTrace.NormalizeRegistry(@"\REGISTRY\USER\S-1-5-21-1\Software\Vendor\Product", "S-1-5-21-1", true) ==
                (@"HKCU\Software\Vendor\Product", 0) &&
            InstallationTrace.NormalizeRegistry(@"\REGISTRY\USER\S-1-5-21-11\Software\Vendor\Product", "S-1-5-21-1", true) is null,
            "Registry paths preserve WOW64 view and exact current-user scope");
        Check(InstallationActivity.IsNewMsiLaunch("msiexec.exe", "msiexec.exe /i \"C:\\Installers\\Product setup.msi\" /qn") &&
            InstallationActivity.IsNewMsiLaunch("msiexec.exe", "msiexec.exe /quiet /i \"C:\\Installers\\Owned package.msi\"") &&
            InstallationActivity.IsNewMsiLaunch("msiexec.exe", "msiexec.exe /package C:\\Installers\\App.msi") &&
            !InstallationActivity.IsNewMsiLaunch("msiexec.exe", "msiexec.exe /i C:\\Installers\\App.msi /x {4ED054B1-EE42-4F97-B905-712028752275}") &&
            !InstallationActivity.IsNewMsiLaunch("msiexec.exe", "msiexec.exe /i {4ED054B1-EE42-4F97-B905-712028752275}") &&
            !InstallationActivity.IsNewMsiLaunch("msiexec.exe", "msiexec.exe /x C:\\Installers\\App.msi") &&
            !InstallationActivity.IsNewMsiLaunch("setup.exe", "msiexec.exe /i C:\\Installers\\App.msi"),
            "Automatic MSI detection validates the caller and excludes removals and maintenance by product code");
        Check(!InstallationActivity.ConfirmWindowsInstallerProcess(Environment.ProcessId, started),
            "The native process-image check rejects an unrelated apphost even with a current PID and timestamp");
        var autoTree = new InstallationProcessEvidence();
        autoTree.Started(11, 3, "msiexec.exe", started, 12, detectedInstaller: true);
        autoTree.Started(12, 11, "helper.exe", started.AddMilliseconds(1), 13);
        Check(autoTree.Processes is [{ Confidence: "Medium", Evidence: "DetectedMsiLaunch" }, { Role: "Child", Confidence: "Medium" }],
            "Detected MSI trees keep medium attribution for the root and child");
        var exeTree = new InstallationProcessEvidence();
        exeTree.Started(21, 4, "owned-setup-x64.exe", started, 22, detectedExe: true);
        exeTree.Started(22, 21, "owned-helper.exe", started.AddMilliseconds(1), 23);
        Check(InstallationActivity.IsExeInstallerCandidate("owned-setup-x64.exe") &&
            !InstallationActivity.IsExeInstallerCandidate("uninstall-setup.exe") && !InstallationActivity.IsExeInstallerCandidate("setup.pdf") &&
            InstallationActivity.HasInstallerVersionMetadata("Inno Setup", null, null) &&
            !InstallationActivity.HasInstallerVersionMetadata("setup", null, "setup.exe") &&
            exeTree.Processes is [{ Confidence: "Medium", Evidence: "DetectedExeLaunch" }, { Role: "Child", Confidence: "Medium" }],
            "EXE installer detection demands known metadata and bounds automatic parent and child attribution");
        Check(InstallationActivity.RegistryArtifact(@"HKLM\SYSTEM\ControlSet001\Services\Owned\Parameters") == "Service" &&
            InstallationActivity.RegistryArtifact(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\TaskCache\Tree\Owned") == "ScheduledTask" &&
            InstallationActivity.RegistryArtifact(@"HKCU\Software\Microsoft\Windows\CurrentVersion\RunOnce") == "Startup" &&
            InstallationActivity.RegistryArtifact(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run") == "Startup" &&
            InstallationTrace.NormalizeRegistry(@"\REGISTRY\USER\S-1-5-21-1_Classes\CLSID\{4ED054B1-EE42-4F97-B905-712028752275}\InprocServer32", "S-1-5-21-1", true)
                is { } com && InstallationActivity.RegistryArtifact(com.Path) == "ComRegistration" &&
            InstallationActivity.RegistryArtifact(@"HKLM\SYSTEM\ControlSet001\ServicesBackup\Owned") is null,
            "Artifact classification uses exact Windows scopes for services, tasks, startup and COM");
        var task = """
            <Task xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task"><Actions><Exec>
            <Command>C:\Program Files\Owned\worker.exe</Command><Arguments>C:\Elsewhere</Arguments>
            </Exec></Actions></Task>
            """;
        using var taskXml = new MemoryStream(Encoding.UTF8.GetBytes(task));
        using var unsafeXml = new MemoryStream(Encoding.UTF8.GetBytes("<!DOCTYPE Task [<!ENTITY invalid 'A'>]>" + task));
        using var siblingXml = new MemoryStream(Encoding.UTF8.GetBytes(task.Replace(@"\Owned\", @"\OwnedOther\", StringComparison.Ordinal)));
        var rejectedDtd = false;
        try { ResidualScanService.TaskTargetsFormerInstall(unsafeXml, root); }
        catch (XmlException) { rejectedDtd = true; }
        Check(ResidualScanService.TaskTargetsFormerInstall(taskXml, root) && !ResidualScanService.TaskTargetsFormerInstall(siblingXml, root) && rejectedDtd,
            "Task references require a canonical action path and reject XML document types");
        const string taskRoot = @"C:\Windows\System32\Tasks";
        Check(InstallationActivity.ScheduledTaskFile(taskRoot, @"\Vendor\Task") == taskRoot + @"\Vendor\Task" &&
            InstallationActivity.ScheduledTaskFile(taskRoot, @"\Vendor\..\..\Other") is null &&
            InstallationActivity.ScheduledTaskFile(taskRoot, @"\C:\Other") is null &&
            InstallationActivity.ScheduledTaskFile(taskRoot, @"\\server\share\task") is null,
            "Task history names resolve inside the scheduler folder and reject absolute or traversal syntax");
        const string inproc = @"HKLM\Software\Classes\CLSID\{4ED054B1-EE42-4F97-B905-712028752275}\InprocServer32";
        const string localServer = @"HKLM\Software\Classes\CLSID\{4ED054B1-EE42-4F97-B905-712028752275}\LocalServer32";
        var comEvent = new InstallationChange("RegistryEvent", "ValueSet", inproc, started, "During", "ProcessObserved", View: 64,
            Confidence: "High", Evidence: "EtwRegistryOperation", ProcessId: 10, ProcessStartedAt: started, ValueName: "CodeBase", Artifact: "ComRegistration");
        Check(InstallationJournal.CanReviewComObservation(comEvent) && !InstallationJournal.CanReviewObservation(comEvent) &&
            !InstallationJournal.CanReviewComObservation(comEvent with { Confidence = "Medium" }) &&
            !InstallationJournal.CanReviewComObservation(comEvent with { Path = inproc + "\\Other" }),
            "COM candidates accept exact process-observed server values without making them cleanup evidence");
        Check(ResidualPathOwnership.ComServerClaimsRoot(root, inproc, "mscoree.dll", "file:///C:/Program%20Files/Owned/server.dll") &&
            ResidualPathOwnership.ComServerClaimsRoot(root, localServer, "\"" + root + "\\server.exe\" /embedding", null) &&
            !ResidualPathOwnership.ComServerClaimsRoot(root, inproc, "mscoree.dll", "file://other/C:/Program%20Files/Owned/server.dll") &&
            !ResidualPathOwnership.ComServerClaimsRoot(root, inproc, root + "Other\\server.dll", null),
            "COM path matching covers managed CodeBase and local servers while excluding remote and sibling registrations");
        Check(ResidualPathOwnership.InstallLocationsOverlap(root, @"C:\Program Files") &&
            ResidualPathOwnership.IconClaimsRoot(root, "\"" + root + "\\app.dll\",5") &&
            ResidualPathOwnership.CommandClaimsRoot(root, "\"" + root + "\\uninstall.exe\" /quiet") &&
            !ResidualPathOwnership.CommandClaimsRoot(root, "C:\\Other\\app.exe \"" + root + "\\item.dll\"") &&
            !ResidualPathOwnership.FileClaimsRoot(root, root + "Sibling\\file.dll"),
            "Ownership guards cover ancestor roots, icon resources and executable references without using unrelated arguments or path prefixes");
        return 0;
    }

    private static void Check(bool result, string message)
    {
        if (!result) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }
}
