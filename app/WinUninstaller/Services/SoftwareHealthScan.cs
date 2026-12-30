using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Security;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;
using WinUninstaller.Models;

namespace WinUninstaller.Services;

internal static class SoftwareHealthScan
{
    internal sealed record Finding(string Name, string Evidence, string Reason, string? AppId = null);
    internal sealed record Result(string Key, string State, int Checked, int Count, Finding[] Findings);
    internal sealed record Inventory(IReadOnlyList<InstalledApp> Apps, bool Available, bool Complete);
    private const int HistoryLimit = 24;
    private const int FileLimit = 2048;
    private static readonly HashSet<string> InstallerExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".msi", ".msp", ".msix", ".msixbundle", ".appx", ".appxbundle" };

    internal sealed class Check(string key)
    {
        private const int DisplayLimit = 40;
        private readonly List<Finding> _findings = [];
        private int _count;
        internal int Checked { get; set; }
        internal string? State { get; set; }
        internal void Add(string name, string evidence, string reason, string? appId = null)
        {
            _count++;
            if (_findings.Count < DisplayLimit) _findings.Add(new(Bound(name, 300), Bound(evidence, 640), reason, appId));
        }
        internal Result Finish() => new(key, State ?? (_count > 0 ? "Findings" : "Clear"), Checked, _count, _findings.ToArray());
    }

    internal static void Scan(Inventory inventory, Func<int, IReadOnlyList<UninstallRecord>> history, string? installerFolder,
        Action<Result> publish, CancellationToken token)
    {
        Run("leftovers", check => Leftovers(check, history, token));
        Run("outdated", check => ForInventory(check, () => ParallelVersions(check, inventory.Apps, token)));
        Run("redundant", check => BrowserCaches(check, token));
        Run("hibernation", check => Startup(check, token));
        Run("permissions", check => ForInventory(check, () => Permissions(check, inventory.Apps, token)));
        Run("notifications", check => ForInventory(check, () => Notifications(check, inventory.Apps, token)));
        Run("stubborn", check => ForInventory(check, () => UninstallCommands(check, inventory.Apps, token)));
        Run("packages", check => InstallerFiles(check, installerFolder, token));
        Run("malicious", check => SecurityHistory(check, token));

        void ForInventory(Check check, Action scan)
        {
            if (!inventory.Available) { check.State = "NoInventory"; return; }
            scan();
            if (!inventory.Complete && check.State != "Failed") check.State = "Partial";
        }

        void Run(string key, Action<Check> scan)
        {
            token.ThrowIfCancellationRequested();
            var check = new Check(key);
            try { scan(check); }
            catch (Exception ex) when (ReadFailure(ex) || ex is SqliteException)
            { check.State = check.Checked > 0 ? "Partial" : "Failed"; }
            publish(check.Finish());
        }
    }

    private static void Leftovers(Check check, Func<int, IReadOnlyList<UninstallRecord>> history, CancellationToken token)
    {
        var records = history(HistoryLimit + 1);
        if (records.Count > HistoryLimit) check.State = "Partial";
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<InstalledApp>();
        foreach (var record in records.Take(HistoryLimit))
        {
            token.ThrowIfCancellationRequested();
            if (!record.Success || record.Outcome != "Succeeded" || !seen.Add(record.AppId)) continue;
            if (!ResidualHistoryIdentity.TryRestore(record, out var app) || app is null)
            { check.State = "Partial"; continue; }
            // Current package-family removal may need deployment APIs; use the same Win32 presence check as History.
            if (app.Source != "Registry") { check.State = "Partial"; continue; }
            candidates.Add(app);
        }
        var results = new (IReadOnlyList<ResidualItem> Items, bool Partial)[candidates.Count];
        Parallel.For(0, candidates.Count, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = token }, index =>
        {
            try
            {
                var partial = false;
                var items = ResidualScanService.FindHistoryCandidates(candidates[index], _ => partial = true, token);
                results[index] = (items, partial);
            }
            catch (Exception ex) when (ReadFailure(ex)) { results[index] = ([], true); }
        });
        for (var index = 0; index < results.Length; index++)
        {
            var app = candidates[index];
            var (items, partial) = results[index];
            check.Checked++;
            if (partial) check.State = "Partial";
            foreach (var item in items) check.Add(app.Name, item.Path, "HistoryCandidate");
        }
        if (check.Checked == 0 && check.State is null) check.State = "NoHistory";
    }

    internal static void ParallelVersions(Check check, IReadOnlyList<InstalledApp> apps, CancellationToken token)
    {
        var candidates = apps.Where(app => !string.IsNullOrWhiteSpace(app.Publisher) && !string.IsNullOrWhiteSpace(app.Name))
            .Select(app => (App: app, Version: NumericVersion(app.Version)))
            .Where(item => item.Version is not null)
            .GroupBy(item => item.App.Name.Trim() + "\0" + item.App.Publisher.Trim(), StringComparer.OrdinalIgnoreCase);
        foreach (var group in candidates)
        {
            token.ThrowIfCancellationRequested();
            var newest = group.MaxBy(item => item.Version);
            foreach (var (app, version) in group)
            {
                check.Checked++;
                if (version < newest.Version) check.Add(app.Name, $"{app.Version} → {newest.App.Version}", "ParallelVersion");
            }
        }
    }

    private static Version? NumericVersion(string? display) =>
        !string.IsNullOrWhiteSpace(display) && Version.TryParse(display.Trim(), out var version)
        ? new Version(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision)) : null;

    private static void BrowserCaches(Check check, CancellationToken token)
    {
        foreach (var (browser, root) in BrowserExtensionInventoryService.CurrentUserRoots())
        {
            token.ThrowIfCancellationRequested();
            if (!ExistingLocalDirectory(root, check)) continue;
            var profiles = Directory.EnumerateDirectories(root, "*", TopLevel()).Where(path =>
                Path.GetFileName(path) == "Default" || Path.GetFileName(path).StartsWith("Profile ", StringComparison.Ordinal)).Take(21).ToArray();
            if (profiles.Length > 20) check.State = "Partial";
            foreach (var profile in profiles.Length == 0 ? [root] : profiles.Take(20))
            foreach (var name in new[] { "Cache", "Code Cache", "GPUCache" })
            {
                token.ThrowIfCancellationRequested();
                check.Checked++;
                var path = Path.Combine(profile, name);
                try
                {
                    if (ExistingLocalDirectory(path, check) && Directory.EnumerateFileSystemEntries(path, "*", TopLevel()).Any())
                        check.Add(browser, path, "BrowserCache");
                }
                catch (Exception ex) when (ReadFailure(ex)) { check.State = "Partial"; }
            }
        }
    }

    private static void Startup(Check check, CancellationToken token)
    {
        var inventory = StartupInventoryService.Scan(includeIcons: false);
        if (inventory.FailedSources > 0) check.State = "Partial";
        foreach (var item in inventory.Items)
        {
            token.ThrowIfCancellationRequested();
            check.Checked++;
            if (item.Status == "Enabled" && item.ChangeToken is not null && item.Executable is not null)
                check.Add(item.Name, item.Executable, "StartupCandidate");
        }
    }

    private static void Permissions(Check check, IReadOnlyList<InstalledApp> apps, CancellationToken token)
    {
        const string baseKey = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\";
        var packages = Packages(apps);
        foreach (var capability in new[] { "webcam", "microphone", "location" })
        {
            token.ThrowIfCancellationRequested();
            using var root = Registry.CurrentUser.OpenSubKey(baseKey + capability);
            if (root is null) continue;
            foreach (var (id, name) in packages)
            {
                token.ThrowIfCancellationRequested();
                check.Checked++;
                try
                {
                    using var entry = root.OpenSubKey(id);
                    if (entry?.GetValue("Value") is string value && value.Equals("Allow", StringComparison.OrdinalIgnoreCase))
                        check.Add(name, id, capability);
                }
                catch (Exception ex) when (ReadFailure(ex)) { check.State = "Partial"; }
            }
        }
        if (check.Checked == 0 && check.State is null) check.State = "NoSettings";
    }

    private static void Notifications(Check check, IReadOnlyList<InstalledApp> apps, CancellationToken token)
    {
        var packages = Packages(apps);
        using var root = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings");
        if (root is null) { check.State = "NoSettings"; return; }
        var keys = root.GetSubKeyNames();
        if (keys.Length > FileLimit) check.State = "Partial";
        foreach (var key in keys.Take(FileLimit))
        {
            token.ThrowIfCancellationRequested();
            if (!packages.TryGetValue(key.Split('!', 2)[0], out var name)) continue;
            check.Checked++;
            try
            {
                using var entry = root.OpenSubKey(key);
                if (entry?.GetValue("Enabled") is int enabled && enabled == 1)
                    check.Add(name, key, "NotificationsEnabled");
            }
            catch (Exception ex) when (ReadFailure(ex)) { check.State = "Partial"; }
        }
        if (check.Checked == 0 && check.State is null) check.State = "NoSettings";
    }

    private static Dictionary<string, string> Packages(IReadOnlyList<InstalledApp> apps) => apps
        .Where(app => app.Source == "MSIX" && app.PackageFamilyName is { Length: > 0 and <= 255 } &&
            app.PackageFamilyName.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-'))
        .GroupBy(app => app.PackageFamilyName, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(group => group.Key, group => group.First().Name, StringComparer.OrdinalIgnoreCase);

    internal static void UninstallCommands(Check check, IReadOnlyList<InstalledApp> apps, CancellationToken token)
    {
        foreach (var app in apps)
        {
            token.ThrowIfCancellationRequested();
            if (app.Source != "Registry" || app.IsRemovalBlocked) continue;
            check.Checked++;
            try
            {
                var (image, _) = RegisteredUninstallCommand.SplitCommand(Environment.ExpandEnvironmentVariables(
                    string.IsNullOrWhiteSpace(app.UninstallString) ? app.QuietUninstallString ?? "" : app.UninstallString));
                if (image.StartsWith(@"\\", StringComparison.Ordinal)) { check.State = "Partial"; continue; }
                var command = RegisteredUninstallCommand.PrepareLaunch(app, preferQuiet: false);
                if (MsiInstallationContext.MissingLocalPackage(app, command) is { } package)
                    check.Add(app.Name, package, "MissingMsiCache");
            }
            catch (RegisteredUninstallCommand.LaunchValidationException ex)
            {
                var canReview = ex.FailureCode is "MissingExecutable" or "MissingUninstallCommand" &&
                    BrokenRegistrationReview.Capture(app) is not null;
                check.Add(app.Name, app.RegistryKeyPath, ex.FailureCode == "None" ? "UnsupportedCommand" : ex.FailureCode, canReview ? app.Id : null);
            }
            catch (Exception ex) when (ReadFailure(ex)) { check.State = "Partial"; }
        }
        if (check.Checked == 0 && check.State is null) check.State = "NoInventory";
    }

    private static void InstallerFiles(Check check, string? folder, CancellationToken token)
    {
        if (folder is null) { check.State = "ChooseFolder"; return; }
        if (!ExistingLocalDirectory(folder, check)) { check.State = "Failed"; return; }
        foreach (var file in Directory.EnumerateFiles(folder, "*", TopLevel()))
        {
            token.ThrowIfCancellationRequested();
            if (check.Checked == FileLimit) { check.State = "Partial"; return; }
            check.Checked++;
            var extension = Path.GetExtension(file);
            if (InstallerExtensions.Contains(extension)) check.Add(Path.GetFileName(file), file, "InstallerPackage");
            else if (IsPossibleSetupFile(file)) check.Add(Path.GetFileName(file), file, "PossibleInstaller");
        }
    }

    internal static bool IsPossibleSetupFile(string file)
    {
        const StringComparison ignoreCase = StringComparison.OrdinalIgnoreCase;
        if (!Path.GetExtension(file).Equals(".exe", ignoreCase)) return false;
        var name = Path.GetFileNameWithoutExtension(file);
        // An uninstall utility can have its own installer (e.g. Uninstaller77-Setup.exe).
        if (name.EndsWith("-Setup", ignoreCase) || name.EndsWith("_Setup", ignoreCase)) return true;
        return !name.Contains("uninstall", ignoreCase) && !name.StartsWith("unins", ignoreCase) &&
            (InstallationActivity.IsExeInstallerCandidate(file) || name.StartsWith("setup", ignoreCase) ||
             name.EndsWith("setup", ignoreCase) || name.EndsWith("installer", ignoreCase));
    }

    private static void SecurityHistory(Check check, CancellationToken token)
    {
        // Report Defender's recorded detections as history. The scan does not determine current threat status.
        try
        {
            const string channel = "Microsoft-Windows-Windows Defender/Operational";
            const string query = "*[System[Provider[@Name='Microsoft-Windows-Windows Defender'] and EventID=1116 and TimeCreated[timediff(@SystemTime) <= 2592000000]]]";
            using var reader = new EventLogReader(new EventLogQuery(channel, PathType.LogName, query) { ReverseDirection = true });
            for (var index = 0; index <= 16; index++)
            {
                token.ThrowIfCancellationRequested();
                using var entry = reader.ReadEvent(TimeSpan.FromSeconds(1));
                if (entry is null) break;
                if (index == 16) { check.State = "Partial"; break; }
                check.Checked++;
                var threat = XDocument.Parse(entry.ToXml()).Descendants()
                    .FirstOrDefault(node => node.Name.LocalName == "Data" && node.Attribute("Name")?.Value == "Threat Name")?.Value;
                var date = entry.TimeCreated?.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture) ?? "";
                check.Add(string.IsNullOrWhiteSpace(threat) ? "Microsoft Defender" : threat, date, "DefenderDetection");
            }
        }
        catch (Exception ex) when (ex is EventLogException or System.Xml.XmlException || ReadFailure(ex)) { check.State = "Partial"; }

        var extensions = BrowserExtensionInventoryService.ScanRoots(BrowserExtensionInventoryService.CurrentUserRoots(),
            _ => check.State = "Partial", includeIcons: false, cancellationToken: token);
        foreach (var extension in extensions)
        {
            token.ThrowIfCancellationRequested();
            check.Checked++;
            if (extension.EnabledState != "Disabled" && extension.Permissions.Concat(extension.HostPermissions).Concat(extension.ContentScriptHosts)
                .Any(permission => permission is "<all_urls>" or "*://*/*" or "http://*/*" or "https://*/*" or "nativeMessaging"))
                check.Add(extension.Name, $"{extension.Browser} · {extension.Id}", "BroadPermission");
        }
    }

    private static EnumerationOptions TopLevel() => new() { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };

    private static bool ExistingLocalDirectory(string path, Check check)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        try { return InstallationJournal.LocalPathWithoutLinks(path) && (File.GetAttributes(path) & FileAttributes.Directory) != 0; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception ex) when (ReadFailure(ex)) { check.State = "Partial"; return false; }
    }

    private static bool ReadFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException;
    private static string Bound(string value, int limit) => value.Length <= limit ? value : value[..limit];
}
