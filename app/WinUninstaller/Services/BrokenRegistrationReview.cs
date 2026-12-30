using System.IO;
using System.Security;
using System.Security.AccessControl;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using WinUninstaller.Models;

namespace WinUninstaller.Services;

// Forced removal is limited to an orphaned per-user EXE entry. The backup is an exact leaf export.
internal static partial class BrokenRegistrationReview
{
    private const StringComparison IgnoreCase = StringComparison.OrdinalIgnoreCase;
    internal sealed record Evidence(string Path, string MissingRoot, string? MissingUninstaller, long Generation, long LastWrite, string Fingerprint);

    internal static bool SupportedIdentity(InstalledApp app) => app.Source == "Registry" && !app.IsSystemComponent &&
        !app.IsRemovalBlocked && app.InstallerType is not (InstallType.Msi or InstallType.Msix) &&
        app.RegistryKeyPath.StartsWith(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\", IgnoreCase) &&
        UninstallBroker.IsRegistrationPath(app.RegistryKeyPath) && app.RegistryKeyPath.IndexOfAny(['\0', '\r', '\n', '[', ']']) < 0 &&
        !string.IsNullOrWhiteSpace(app.Publisher) && !app.Publisher.StartsWith("Microsoft", IgnoreCase) &&
        !app.Publisher.StartsWith("Windows", IgnoreCase) &&
        !Guid.TryParse(app.RegistryKeyPath[(app.RegistryKeyPath.LastIndexOf('\\') + 1)..], out _);

    internal static Evidence? Capture(InstalledApp selected)
    {
        if (!SupportedIdentity(selected) || ResidualRuleEngine.RequiresReviewOnly(selected)) return null;
        try
        {
            var current = RegistryDiscoveryService.ReadExactRegistration(selected.RegistryKeyPath);
            if (current is null || !SupportedIdentity(current) || current.Id != selected.Id ||
                current.RegistrationGeneration is not long generation || generation != selected.RegistrationGeneration ||
                !UninstallService.SameMsiRetryIdentity(selected, current) || !TryMissingRoot(current.InstallLocation, out var root)) return null;
            using var hive = OpenUser();
            using var leaf = OpenLeaf(hive, current.RegistryKeyPath[5..], RegistryRights.ReadKey);
            if (leaf is null || ReadValues(leaf) is not { } values ||
                !ValidateValues(current.RegistryKeyPath, root, values, MissingPath, out var executable) ||
                UninstallRegistration.ReadLastWrite(leaf.Handle) is not long lastWrite ||
                lastWrite != generation || ResidualPathOwnership.HasConflictingReference(root, current.RegistryKeyPath)) return null;
            return new(current.RegistryKeyPath, root, executable, generation, lastWrite, Fingerprint(values));
        }
        catch (Exception ex) when (ReadFailure(ex)) { return null; }
    }

    private static bool TryMissingRoot(string location, out string root)
    {
        root = "";
        if (!Path.IsPathFullyQualified(location) || location.Length > 512 || location.StartsWith(@"\\", IgnoreCase)) return false;
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(location));
        if (root.Contains('~') || root.AsSpan(2).IndexOf(':') >= 0 ||
            root[3..].Split('\\').Any(segment => segment.EndsWith('.') || segment.EndsWith(' '))) return false;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var bases = new[] { Path.Combine(local, "Programs"), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) };
        var parent = Path.GetDirectoryName(root);
        return parent is not null && bases.Any(basePath => Path.IsPathFullyQualified(basePath) &&
            parent.Equals(Path.TrimEndingDirectorySeparator(basePath), IgnoreCase)) &&
            InstallationJournal.LocalPathWithoutLinks(parent) && MissingPath(root);
    }

    private static bool MissingPath(string path)
    {
        try { _ = File.GetAttributes(path); return false; }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return true; }
    }

    internal static (ResidualScanService.PermanentDisposition Disposition, string? BackupPath) Remove(
        InstalledApp app, Evidence evidence, string dataDirectory, CancellationToken token)
    {
        if (Capture(app) != evidence) return (ResidualScanService.PermanentDisposition.Changed, null);
        string? backup = null;
        try
        {
            token.ThrowIfCancellationRequested();
            var root = Path.Combine(dataDirectory, "Quarantine", BackupFolder);
            QueueProtectionService.EnsureBackupDirectory(root);
            var destination = Path.Combine(root, Guid.NewGuid().ToString("N") + ".reg");
            using var hive = OpenUser();
            using var leaf = OpenLeaf(hive, evidence.Path[5..], RegistryRights.ReadKey | RegistryRights.Delete);
            if (leaf is null || ReadValues(leaf) is not { } values || Fingerprint(values) != evidence.Fingerprint ||
                UninstallRegistration.ReadLastWrite(leaf.Handle) != evidence.LastWrite)
                return (ResidualScanService.PermanentDisposition.Changed, backup);
            backup = SaveReceipt(destination, evidence, values);
            using var manifest = new FileStream(backup, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var export = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (manifest.Length is <= 0 or > MaxReceiptBytes || JsonSerializer.Deserialize<Receipt>(manifest) is not
                { Version: 1, Evidence: { } saved, Values: { } savedValues } receipt || saved != evidence ||
                Fingerprint(savedValues) != evidence.Fingerprint || !MatchesBackup(receipt, export))
                return (ResidualScanService.PermanentDisposition.Changed, backup);
            token.ThrowIfCancellationRequested();
            if (Capture(app) != evidence || UninstallRegistration.ReadLastWrite(leaf.Handle) != evidence.LastWrite || leaf.SubKeyCount != 0)
                return (ResidualScanService.PermanentDisposition.Changed, backup);
            if (NtDeleteKey(leaf.Handle) != 0) return (ResidualScanService.PermanentDisposition.Inaccessible, backup);
            leaf.Dispose();
            var absent = UninstallRegistration.Read(evidence.Path).State == UninstallRegistration.Presence.Absent;
            return (absent ? ResidualScanService.PermanentDisposition.Deleted : ResidualScanService.PermanentDisposition.Changed, backup);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { return (ResidualScanService.PermanentDisposition.Retained, backup); }
        catch (Exception ex) when (ReadFailure(ex) || ex is InvalidOperationException or JsonException)
        { return (ResidualScanService.PermanentDisposition.Inaccessible, backup); }
    }

    private static RegistryKey OpenUser() => RegistryKey.OpenBaseKey(RegistryHive.CurrentUser,
        Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Default);

    private static RegistryKey? OpenLeaf(RegistryKey root, string relative, RegistryRights rights)
    {
        const int openLink = 8;
        if (RegOpenKeyEx(root.Handle, relative, openLink, (int)rights, out var handle) == 0)
            return RegistryKey.FromHandle(handle, root.View);
        handle?.Dispose();
        return null;
    }

    [DllImport("advapi32.dll", EntryPoint = "RegOpenKeyExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegOpenKeyEx(SafeRegistryHandle key, string subKey, int options, int desired, out SafeRegistryHandle result);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtDeleteKey(SafeRegistryHandle key);

    private static bool ReadFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException or SecurityException;
}
