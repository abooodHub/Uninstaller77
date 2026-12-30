using System.IO;
using Microsoft.Win32;
using WinUninstaller.Models;

namespace WinUninstaller.Services;

public partial class ResidualScanService
{
    internal static string? RecordedUninstaller(InstalledApp app)
    {
        var (exe, _) = RegisteredUninstallCommand.SplitCommand(app.UninstallString);
        return exe.Length <= 1024 && Path.IsPathFullyQualified(exe) && exe.EndsWith(".exe", PathComparison) ? exe : null;
    }

    // Used only to find associations. Never populate InstallLocation from this inference.
    internal static string DiscoveryRoot(InstalledApp app)
    {
        if (!string.IsNullOrWhiteSpace(app.InstallLocation)) return app.InstallLocation;
        var icon = ShellUninstallContextMenuService.GetDisplayIconExecutable(app.DisplayIcon);
        if (icon == null || RecordedUninstaller(app) is not { } uninstall || SamePath(icon, uninstall)) return "";
        var root = Path.GetDirectoryName(icon);
        return root != null && SamePath(root, Path.GetDirectoryName(uninstall)) && !IsReservedPath(root) &&
            !ProtectedRoots.Any(path => SamePath(root, path)) &&
            !ProtectedTrees.Any(path => Path.IsPathFullyQualified(path) && Overlaps(root, path)) &&
            SafeSegment(Path.GetFileName(root)) && string.Equals(Path.GetFileNameWithoutExtension(icon), Path.GetFileName(root), PathComparison)
            ? root : "";
    }

    // Electron Builder's configuration names a cache directory relative to LocalAppData.
    // Accept a single literal directory name only. This hint grants no deletion rights.
    internal static string? ReadUpdaterDirectory(InstalledApp app)
    {
        try
        {
            var root = DiscoveryRoot(app);
            if (!Path.IsPathFullyQualified(root) || IsReservedPath(root)) return null;
            var file = Path.Combine(root, "resources", "app-update.yml");
            if (!InstallationJournal.LocalPathWithoutLinks(file) || !File.Exists(file)) return null;
            using var stream = File.OpenRead(file);
            if (stream.Length > 16384) return null;
            var buffer = new byte[stream.Length];
            stream.ReadExactly(buffer);
            var matches = System.Text.Encoding.UTF8.GetString(buffer).Split('\n')
                .Where(line => line.StartsWith("updaterCacheDirName:", StringComparison.Ordinal)).ToArray();
            if (matches.Length != 1) return null;
            var dir = matches[0]["updaterCacheDirName:".Length..].Trim().Trim('"', '\'');
            return ValidUpdaterDirectory(dir) ? dir : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return null; }
    }

    internal static bool ValidUpdaterDirectory(string? value) => value != null && SafeSegment(value) &&
        value.EndsWith("-updater", PathComparison) && value.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or ' ');

    internal static bool MatchesProductMetadata(InstalledApp app, string? product, string? publisher) =>
        !string.IsNullOrWhiteSpace(app.Publisher) && !string.IsNullOrWhiteSpace(product) &&
        string.Equals(product.Trim(), app.Name.Trim(), PathComparison) &&
        string.Equals(publisher?.Trim(), app.Publisher.Trim(), PathComparison);

    private static bool HasProductBinary(string folder, InstalledApp app)
    {
        // Inspect only two fixed children. Never load or execute them.
        foreach (var name in new[] { "installer.exe", Path.GetFileName(ShellUninstallContextMenuService.GetDisplayIconExecutable(app.DisplayIcon)) })
        {
            if (string.IsNullOrEmpty(name)) continue;
            var file = Path.Combine(folder, name);
            if (!File.Exists(file) || !InstallationJournal.LocalPathWithoutLinks(file)) continue;
            try
            {
                var version = System.Diagnostics.FileVersionInfo.GetVersionInfo(file);
                if (MatchesProductMetadata(app, version.ProductName, version.CompanyName)) return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
        }
        return false;
    }

    internal static bool IdentityToken(string text, IEnumerable<string> names) =>
        names.Any(name => text.Equals(name, PathComparison) ||
            text.Split('.', '-', '_', ' ').Contains(name, StringComparer.OrdinalIgnoreCase));

    internal static ResidualItem ShellHandler(string path, string? command, string? icon)
    {
        var (target, _) = RegisteredUninstallCommand.SplitCommand(command ?? "");
        var exact = icon != null && Path.IsPathFullyQualified(target) && target.Equals(icon, PathComparison);
        return new() { Type = ResidualType.RegistryKey, Path = path,
            Confidence = exact ? ConfidenceLevel.Medium : ConfidenceLevel.Low,
            EvidenceClass = exact ? ResidualEvidenceClass.Probable : ResidualEvidenceClass.Uncertain,
            Reason = exact ? "The shell handler names this product and points to its registered executable."
                : "The shell handler name matches; its command does not establish ownership." };
    }

    private static void AddShellEvidence(RegistryKey root, string prefix, RegistryView view, HashSet<string> names,
        string? icon, List<ResidualItem> items, HashSet<string> seen, Action<string> unavailable, CancellationToken ct)
    {
        // These Classes protocol/ProgID and Explorer usage branches are shared across views.
        if (view == RegistryView.Registry32 && Environment.Is64BitOperatingSystem) return;
        void Keep(ResidualItem item) { if (seen.Add(item.Path)) items.Add(item); }
        const string classes = @"Software\Classes\";
        using var classRoot = root.OpenSubKey(@"Software\Classes");
        if (classRoot != null)
        {
            var all = classRoot.GetSubKeyNames();
            if (all.Length > 8192) unavailable("Shell class enumeration limit reached.");
            var handlers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var known = all.Take(8192).ToArray();
            foreach (var id in known.Where(id => !id.StartsWith('.') && IdentityToken(id, names))
                .Concat(icon == null ? [] : new[] { @"Applications\" + Path.GetFileName(icon) }))
            {
                ct.ThrowIfCancellationRequested();
                using var key = classRoot.OpenSubKey(id);
                if (key == null) continue;
                using var verb = key.OpenSubKey(@"shell\open\command");
                Keep(ShellHandler(prefix + classes + id, verb?.GetValue("") as string, icon));
                handlers.Add(id);
            }
            if (handlers.Count > 0)
                foreach (var ext in known.Where(id => id.StartsWith('.')))
                {
                    ct.ThrowIfCancellationRequested();
                    using var key = classRoot.OpenSubKey(ext);
                    using var open = key?.OpenSubKey("OpenWithProgids");
                    foreach (var id in (open?.GetValueNames() ?? []).Where(handlers.Contains))
                        Keep(new() { Path = prefix + classes + ext + @"\OpenWithProgids\" + id,
                            Type = ResidualType.RegistryValue, EvidenceClass = ResidualEvidenceClass.Shared,
                            Reason = "A shared extension lists the identified application handler." });
                    if (key?.GetValue("") is string progId && handlers.Contains(progId))
                        Keep(new() { Path = prefix + classes + ext, Type = ResidualType.RegistryKey,
                            EvidenceClass = ResidualEvidenceClass.Shared, Reason = "A shared extension defaults to the identified application handler." });
                }
        }
        if (prefix != "HKCU\\") return;
        foreach (var category in new[] { "AppSwitched", "ShowJumpView", "AppLaunch" })
        {
            ct.ThrowIfCancellationRequested();
            var branch = @"Software\Microsoft\Windows\CurrentVersion\Explorer\FeatureUsage\" + category;
            using var usage = root.OpenSubKey(branch);
            var values = usage?.GetValueNames() ?? [];
            if (values.Length > 4096) unavailable("Explorer usage enumeration limit reached.");
            foreach (var value in values.Take(4096))
                if (IdentityToken(Path.GetFileName(value), names))
                    Keep(new() { Path = prefix + branch + "\\" + value, Type = ResidualType.RegistryValue,
                        EvidenceClass = ResidualEvidenceClass.Protected, Reason = "Windows Explorer usage history references the product name." });
        }
    }

    internal static void MeasureContents(ResidualItem item, CancellationToken ct, int limit = 8192)
    {
        var dirs = new Stack<string>();
        dirs.Push(item.Path);
        int files = 0, folders = 0, visited = 0;
        long bytes = 0;
        var partial = false;
        while (dirs.TryPop(out var dir) && visited < limit)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!InstallationJournal.LocalPathWithoutLinks(dir)) { partial = true; continue; }
                foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                {
                    ct.ThrowIfCancellationRequested();
                    if (++visited >= limit) { partial = true; break; }
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) { partial = true; continue; }
                    if (entry is FileInfo file) { bytes += file.Length; files++; }
                    else { dirs.Push(entry.FullName); folders++; }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { partial = true; }
        }
        item.ContainedFiles = files;
        item.ContainedFolders = folders;
        item.SizeBytes = bytes;
        item.CountIncomplete = partial;
    }
}
