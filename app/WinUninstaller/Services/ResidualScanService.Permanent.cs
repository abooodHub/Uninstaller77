using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using WinUninstaller.Models;

namespace WinUninstaller.Services;

public partial class ResidualScanService
{
    internal static bool CanReviewPermanentFiles(InstalledApp app, IReadOnlyList<InstalledApp> queue)
    {
        try
        {
            var root = app.InstallLocation;
            if (!Path.IsPathFullyQualified(root)) return false;
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var sharedRoots = new[] { Path.GetTempPath(), Path.Combine(local, "Programs"), Path.Combine(local, "Packages"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData") };
            var appDataTrees = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), local,
                Path.Combine(Path.GetDirectoryName(local)!, "LocalLow"), Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData) };
            var insideAppData = appDataTrees.Any(parent => IsWithin(root, parent));
            var appDataInstall = IsExplicitAppDataInstallRoot(root, app);
            return !sharedRoots.Any(path => SamePath(root, path)) && (!insideAppData || appDataInstall) &&
                !queue.Any(other => other.Id != app.Id && (ResidualPathOwnership.InstallLocationsOverlap(root, other.InstallLocation) ||
                    ResidualPathOwnership.IconClaimsRoot(root, other.DisplayIcon) ||
                    ResidualPathOwnership.CommandClaimsRoot(root, other.UninstallString) ||
                    ResidualPathOwnership.CommandClaimsRoot(root, other.QuietUninstallString)));
        }
        catch (ArgumentException) { return false; }
    }

    private static bool IsExplicitAppDataInstallRoot(string root, InstalledApp app)
    {
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var low = Path.Combine(Path.GetDirectoryName(local)!, "LocalLow");
            if (!new[] { local, roaming, low }.Any(parent => IsWithin(root, parent)) ||
                !SamePath(root, app.InstallLocation) || IsReservedPath(root)) return false;

            var icon = ShellUninstallContextMenuService.GetDisplayIconExecutable(app.DisplayIcon);
            var (uninstaller, _) = RegisteredUninstallCommand.SplitCommand(app.UninstallString);
            if (icon is null || !Path.IsPathFullyQualified(icon) || !Path.IsPathFullyQualified(uninstaller)) return false;
            var fullIcon = Path.GetFullPath(icon);
            var fullUninstaller = Path.GetFullPath(uninstaller);
            return IsWithin(fullIcon, root) && IsWithin(fullUninstaller, root) && !SamePath(fullIcon, fullUninstaller) &&
                File.Exists(fullIcon) && File.Exists(fullUninstaller) &&
                InstallationJournal.LocalPathWithoutLinks(fullIcon) && InstallationJournal.LocalPathWithoutLinks(fullUninstaller);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return false; }
    }

    internal static Task<IReadOnlyList<ResidualItem>> PreparePermanentReviewAsync(InstalledApp app, ResidualScanResult scan,
        IReadOnlyList<InstalledApp> queue, DesktopShortcutCleanupService.Snapshot? shortcuts = null,
        RegistryResidualEvidence? registryEvidence = null, RegistryResidualCleanupService.OwnershipInventory? previewInventory = null,
        Action<int>? reportProgress = null, CancellationToken stop = default) => Task.Run(() =>
            ToPermanentReview(app, scan, queue, shortcuts, registryEvidence, previewInventory, reportProgress, stop), stop);

    internal static IReadOnlyList<ResidualItem> ToPermanentReview(InstalledApp app, ResidualScanResult scan, IReadOnlyList<InstalledApp> queue,
        DesktopShortcutCleanupService.Snapshot? shortcuts = null, RegistryResidualEvidence? registryEvidence = null,
        RegistryResidualCleanupService.OwnershipInventory? previewInventory = null, Action<int>? reportProgress = null, CancellationToken stop = default)
    {
        var protectedByRule = ResidualRuleEngine.RequiresReviewOnly(app);
        var allowFiles = !protectedByRule && CanReviewPermanentFiles(app, queue);
        var result = new List<ResidualItem>();
        foreach (var item in scan.Items)
        {
            stop.ThrowIfCancellationRequested();
            var installRoot = item.Type == ResidualType.Directory && allowFiles && SamePath(item.Path, app.InstallLocation) && IsEligibleInstallDirectory(item.Path, app);
            var dataRoot = !installRoot && item.OwnershipProof != default && item.Type == ResidualType.Directory &&
                item.EvidenceClass is ResidualEvidenceClass.Probable or ResidualEvidenceClass.Confirmed &&
                IsAppDataCandidate(item.Path, app) && IsEligibleResidualDataRoot(item.Path, app, queue, item.OwnershipProof);
            IReadOnlyList<UnregisteredAppService.Entry>? reviewFiles = item.ReviewedFiles;
            if (dataRoot && reviewFiles is null)
            {
                try { reviewFiles = UnregisteredAppService.Snapshot(item.Path, reportProgress, stop); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { item.CountIncomplete = true; }
            }
            if ((!installRoot && !dataRoot) || RestrictedEvidence(item) || reviewFiles is not { Count: > 0 } files)
            {
                if (protectedByRule) item.EvidenceClass = ResidualEvidenceClass.Protected;
                else if (!allowFiles && !RestrictedEvidence(item) && item.ReviewedFiles is { Count: > 0 }) item.EvidenceClass = ResidualEvidenceClass.Shared;
                item.CanClean = false;
                item.IsSelected = false;
                result.Add(item);
                continue;
            }
            result.AddRange(files.Select(file => new ResidualItem
            {
                Path = Path.Combine(item.Path, file.RelativePath), Type = ResidualType.File,
                SizeBytes = file.Bytes, Confidence = ConfidenceLevel.Medium, ReviewedFingerprint = file.Sha256,
                EvidenceClass = item.EvidenceClass, Reason = installRoot ? item.Reason : "Application data associated with the removed program. Select explicitly to move this file to quarantine.",
                ReviewedRoot = item.Path, OwnershipProof = dataRoot ? item.OwnershipProof : default,
                CanClean = true, CanSelectInBulk = !dataRoot, IsSelected = false
            }));
        }
        if (allowFiles && scan.Completed && shortcuts is not null && shortcuts.Registration.Equals(app.RegistryKeyPath, StringComparison.OrdinalIgnoreCase) &&
            CanReviewShortcuts(app, queue))
        {
            foreach (var link in shortcuts.Candidates)
            {
                if (!IsDesktopShortcut(link.Path) || !IsTargetInFormerRoot(link.Target, app.InstallLocation) ||
                    !ConfirmedMissingFile(link.Target) || !File.Exists(link.Path)) continue;
                long linkBytes;
                try { linkBytes = new FileInfo(link.Path).Length; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                result.RemoveAll(item => item.Type == ResidualType.Shortcut &&
                    item.Path.Equals(link.Path, StringComparison.OrdinalIgnoreCase));
                result.Add(new ResidualItem
                {
                    Type = ResidualType.Shortcut, Path = link.Path, SizeBytes = linkBytes,
                    Confidence = ConfidenceLevel.High,
                    EvidenceClass = ResidualEvidenceClass.Confirmed,
                    Reason = "Captured before uninstall: unchanged desktop shortcut with no arguments and a target inside the former install directory.",
                    ReviewedFingerprint = link.Hash, ReviewedTarget = link.Target, CanClean = true, IsSelected = false
                });
            }
        }
        if (!protectedByRule && scan.Completed && RegistryResidualCleanupService.Promote(app, queue, registryEvidence, previewInventory) is { } registryItem)
        {
            if (registryItem.Type == ResidualType.RegistryKey)
                result.RemoveAll(item => item.Type == ResidualType.RegistryKey &&
                    (item.Path.Equals(registryItem.Path, StringComparison.OrdinalIgnoreCase) ||
                     item.Path.Equals(registryEvidence!.Snapshot.Path, StringComparison.OrdinalIgnoreCase)));
            result.Add(registryItem);
        }
        stop.ThrowIfCancellationRequested();
        return result;
    }

    private static ResidualItem.FolderProof ReadFolderProof(string path, InstalledApp app)
    {
        var proof = ResidualItem.FolderProof.None;
        if (string.IsNullOrWhiteSpace(app.InstallLocation) && SamePath(path, DiscoveryRoot(app)))
            proof |= ResidualItem.FolderProof.RegisteredPaths;
        if (ValidUpdaterDirectory(app.RecordedUpdaterDirectory) &&
            SamePath(path, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), app.RecordedUpdaterDirectory!)))
            proof |= ResidualItem.FolderProof.ConfiguredCache;
        if (HasProductBinary(path, app)) proof |= ResidualItem.FolderProof.ProductBinary;
        return proof;
    }

    internal static bool IsAppDataCandidate(string path, InstalledApp app)
    {
        if (!Path.IsPathFullyQualified(path)) return false;
        var parent = Path.GetDirectoryName(Path.GetFullPath(path));
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new[] { Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), local,
            Path.Combine(Path.GetDirectoryName(local)!, "LocalLow"), Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData) }
            .Any(root => SamePath(parent, root)) && (string.Equals(Path.GetFileName(path), Path.GetFileName(DiscoveryRoot(app)), PathComparison) ||
            ValidUpdaterDirectory(app.RecordedUpdaterDirectory) && SamePath(parent, local) &&
            string.Equals(Path.GetFileName(path), app.RecordedUpdaterDirectory, PathComparison));
    }

    internal static bool IsEligibleResidualDataRoot(string root, InstalledApp app, IReadOnlyList<InstalledApp> queue,
        ResidualItem.FolderProof required = default)
    {
        try
        {
            var full = Path.GetFullPath(root);
            var unshared = !queue.Any(other => other.Id != app.Id && (ResidualPathOwnership.InstallLocationsOverlap(full, other.InstallLocation) ||
                    ResidualPathOwnership.IconClaimsRoot(full, other.DisplayIcon) ||
                    ResidualPathOwnership.CommandClaimsRoot(full, other.UninstallString) ||
                    ResidualPathOwnership.CommandClaimsRoot(full, other.QuietUninstallString)));
            var safe = IsAppDataCandidate(full, app) && !IsReservedPath(full) &&
                !ProtectedRoots.Any(path => SamePath(full, path)) &&
                !ProtectedTrees.Any(path => Path.IsPathFullyQualified(path) && Overlaps(full, path)) &&
                InstallationJournal.LocalPathWithoutLinks(full) &&
                !ResidualPathOwnership.HasConflictingReference(full, app.RegistryKeyPath) &&
                UninstallRegistration.Read(app.RegistryKeyPath).State == UninstallRegistration.Presence.Absent &&
                !ResidualRuleEngine.RequiresReviewOnly(app);
            if (!safe || !unshared) return false;
            var proof = ReadFolderProof(full, app);
            return proof != default && (proof & required) == required;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    internal enum PermanentDisposition { Deleted, Retained, Changed, Inaccessible }
    internal sealed record PermanentAttempt(ResidualItem Item, PermanentDisposition Disposition, string? BackupPath = null);
    internal sealed record PermanentResult(int Deleted, long Bytes, IReadOnlyList<ResidualItem> Kept,
        IReadOnlyList<PermanentAttempt> Attempts);

    private static bool CanReviewShortcuts(InstalledApp app, IReadOnlyList<InstalledApp> queue)
    {
        try
        {
            if (!CanReviewPermanentFiles(app, queue) || !Path.IsPathFullyQualified(app.InstallLocation) ||
                IsReservedPath(app.InstallLocation) ||
                ProtectedRoots.Any(root => SamePath(root, app.InstallLocation)) ||
                ProtectedTrees.Any(root => Path.IsPathFullyQualified(root) && Overlaps(root, app.InstallLocation)) ||
                UninstallRegistration.Read(app.RegistryKeyPath).State != UninstallRegistration.Presence.Absent)
                return false;
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(app.InstallLocation));
            return !ResidualPathOwnership.HasConflictingReference(root, app.RegistryKeyPath);
        }
        catch { return false; }
    }

    private static bool IsDesktopShortcut(string path)
    {
        try
        {
            return IsDesktopShortcutLocation(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
        }
        catch { return false; }
    }

    private static bool IsDesktopShortcutLocation(string path)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return false;
            var parent = Path.GetDirectoryName(Path.GetFullPath(path));
            return parent is not null && new[] { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory) }.Any(root => SamePath(root, parent)) &&
                !HasReparsePointInPath(parent);
        }
        catch { return false; }
    }

    private static bool ConfirmedMissingFile(string path)
    {
        try { _ = File.GetAttributes(path); return false; }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
        catch { return false; }
    }

    private static bool IsTargetInFormerRoot(string target, string root)
    {
        try
        {
            if (!Path.IsPathFullyQualified(target) || !Path.IsPathFullyQualified(root) ||
                !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
            var fullTarget = Path.GetFullPath(target);
            return !IsReservedPath(fullTarget) && IsWithin(fullTarget, Path.GetFullPath(root));
        }
        catch { return false; }
    }

    private static (PermanentDisposition Disposition, string? BackupPath) TryDeleteReviewedShortcut(
        InstalledApp app, IReadOnlyList<InstalledApp> queue, ResidualItem item)
    {
        if (!item.CanClean || item.ReviewedFingerprint is null || item.ReviewedTarget is null ||
            !IsDesktopShortcut(item.Path) || !IsTargetInFormerRoot(item.ReviewedTarget, app.InstallLocation) ||
            !CanReviewShortcuts(app, queue) || !ConfirmedMissingFile(item.ReviewedTarget))
            return (PermanentDisposition.Retained, null);
        string? backup = null, manifest = null;
        var deleted = false;
        try
        {
            var link = ShellShortcutFile.Read(item.Path);
            if (link is null || link.Arguments.Length != 0 || !SamePath(link.Target, item.ReviewedTarget))
                return (PermanentDisposition.Changed, null);
            const uint genericRead = 0x80000000, delete = 0x10000, shareRead = 1, openExisting = 3, openReparsePoint = 0x00200000;
            using var handle = CreateFile(item.Path, genericRead | delete, shareRead, IntPtr.Zero, openExisting, openReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid) return (PermanentDisposition.Inaccessible, null);
            if (!GetFileInformationByHandle(handle, out var info) || info.LinkCount != 1 ||
                (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                !HasExactOpenedPath(handle, Path.GetFullPath(item.Path)))
                return (PermanentDisposition.Changed, null);
            using var stream = new FileStream(handle, FileAccess.Read);
            if (stream.Length != item.SizeBytes || stream.Length > 1024 * 1024 ||
                Convert.ToHexString(SHA256.HashData(stream)) != item.ReviewedFingerprint)
                return (PermanentDisposition.Changed, null);
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WinUninstaller", "Quarantine");
            if (HasReparsePointInPath(Path.GetDirectoryName(root)!) || Directory.Exists(root) && HasReparsePointInPath(root))
                return (PermanentDisposition.Retained, null);
            Directory.CreateDirectory(root);
            backup = Path.Combine(root, Guid.NewGuid().ToString("N") + ".lnk");
            manifest = backup + ".json";
            stream.Position = 0;
            using (var saved = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            { stream.CopyTo(saved); saved.Flush(flushToDisk: true); }
            if (Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(backup))) != item.ReviewedFingerprint)
                return (PermanentDisposition.Inaccessible, null);
            var manifestBytes = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new QuarantineManifest(item.Path, backup, app.Name,
                DateTimeOffset.UtcNow, "Shortcut", item.ReviewedFingerprint), ManifestJsonOptions));
            if (manifestBytes.Length > 16_384) return (PermanentDisposition.Retained, null);
            using (var savedManifest = new FileStream(manifest, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            { savedManifest.Write(manifestBytes); savedManifest.Flush(flushToDisk: true); }
            if (!ConfirmedMissingFile(item.ReviewedTarget) || !CanReviewShortcuts(app, queue) ||
                ResidualRuleEngine.RequiresReviewOnly(app) ||
                !HasExactOpenedPath(handle, Path.GetFullPath(item.Path)))
                return (PermanentDisposition.Changed, null);
            byte disposition = 1;
            if (!SetFileInformationByHandle(handle, 4, ref disposition, 1)) return (PermanentDisposition.Inaccessible, null);
            deleted = true;
            return (PermanentDisposition.Deleted, manifest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return (PermanentDisposition.Inaccessible, null); }
        finally
        {
            // A backup is retained only when its matching manifest describes an actual deletion.
            if (!deleted && backup is not null && manifest is not null)
            {
                try { if (File.Exists(manifest)) File.Delete(manifest); if (File.Exists(backup)) File.Delete(backup); }
                catch { /* An orphaned backup is safer than deleting an unverified shortcut. */ }
            }
        }
    }

    internal static Task<PermanentResult> DeleteReviewedFilesAsync(InstalledApp app, IReadOnlyList<InstalledApp> queue,
        IReadOnlyList<ResidualItem> items, string? quarantineRootOverride = null,
        IProgress<(int Processed, string Path)>? progress = null, CancellationToken stop = default) => Task.Run(() =>
    {
        var kept = new List<ResidualItem>();
        var attempts = new List<PermanentAttempt>();
        long bytes = 0;
        foreach (var item in items)
        {
            if (stop.IsCancellationRequested) break;
            progress?.Report((attempts.Count, item.Path));
            var (disposition, backup) = RestrictedEvidence(item) ||
                ResidualRuleEngine.RequiresReviewOnly(app) ? (PermanentDisposition.Retained, null) : item.Type switch
            {
                ResidualType.Shortcut => TryDeleteReviewedShortcut(app, queue, item),
                ResidualType.RegistryKey or ResidualType.RegistryValue => RegistryResidualCleanupService.Clean(app, queue, item),
                _ => TryDeleteReviewedFile(app, queue, item, quarantineRootOverride)
            };
            attempts.Add(new(item, disposition, backup));
            if (disposition == PermanentDisposition.Deleted) bytes += item.SizeBytes;
            else kept.Add(item);
        }
        return new PermanentResult(attempts.Count - kept.Count, bytes, kept, attempts);
    });

    internal static bool RestrictedEvidence(ResidualItem item) => item.EvidenceClass is ResidualEvidenceClass.Shared or ResidualEvidenceClass.Protected;

    internal static bool AllowsReviewedMutation(ResidualItem item, bool currentlyEligible) => item.CanClean && !RestrictedEvidence(item) && currentlyEligible;

    private static (PermanentDisposition Disposition, string? Backup) TryDeleteReviewedFile(InstalledApp app, IReadOnlyList<InstalledApp> queue,
        ResidualItem item, string? quarantineRootOverride = null)
    {
        if (item.Type != ResidualType.File || !item.CanClean || item.ReviewedFingerprint is null)
            return (PermanentDisposition.Retained, null);
        try
        {
            var path = Path.GetFullPath(item.Path);
            var root = Path.GetFullPath(item.ReviewedRoot ?? app.InstallLocation);
            if (!IsWithin(path, root) || Path.GetRelativePath(root, path).Contains(':'))
                return (PermanentDisposition.Retained, null);
            if (HasReparsePointInPath(path)) return (PermanentDisposition.Changed, null);

            const uint genericRead = 0x80000000, delete = 0x10000, shareRead = 1, openExisting = 3, openReparsePoint = 0x00200000;
            using var handle = CreateFile(path, genericRead | delete, shareRead, IntPtr.Zero, openExisting, openReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                return (error is 2 or 3 ? PermanentDisposition.Changed : PermanentDisposition.Inaccessible, null);
            }
            if (!GetFileInformationByHandle(handle, out var info)) return (PermanentDisposition.Inaccessible, null);
            if (info.LinkCount != 1 || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                !HasExactOpenedPath(handle, path)) return (PermanentDisposition.Changed, null);

            using var stream = new FileStream(handle, FileAccess.Read);
            if (stream.Length != item.SizeBytes || Convert.ToHexString(SHA256.HashData(stream)) != item.ReviewedFingerprint ||
                !HasExactOpenedPath(handle, path)) return (PermanentDisposition.Changed, null);
            // The digest may take time. Re-read current ownership and rules with the exact file handle still held.
            bool Eligible() => item.OwnershipProof == default
                ? CanReviewPermanentFiles(app, queue) && IsEligibleInstallDirectory(root, app)
                : item.OwnershipProof != default && IsEligibleResidualDataRoot(root, app, queue, item.OwnershipProof);
            var eligible = Eligible();
            if (!AllowsReviewedMutation(item, eligible) || !HasExactOpenedPath(handle, path))
                return (PermanentDisposition.Retained, null);

            var quarantine = quarantineRootOverride is null
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinUninstaller", "Quarantine")
                : Path.GetFullPath(quarantineRootOverride);
            if (HasReparsePointInPath(Path.GetDirectoryName(quarantine)!) || Directory.Exists(quarantine) && HasReparsePointInPath(quarantine))
                return (PermanentDisposition.Inaccessible, null);
            Directory.CreateDirectory(quarantine);
            var backup = Path.Combine(quarantine, Guid.NewGuid().ToString("N") + ".residual");
            stream.Position = 0;
            using (var saved = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { stream.CopyTo(saved); saved.Flush(flushToDisk: true); }
            using (var saved = File.OpenRead(backup))
                if (Convert.ToHexString(SHA256.HashData(saved)) != item.ReviewedFingerprint)
            { File.Delete(backup); return (PermanentDisposition.Changed, null); }

            var manifest = backup + ".json";
            var manifestBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new QuarantineManifest(
                path, backup, app.Name, DateTimeOffset.UtcNow, "ResidualFile", item.ReviewedFingerprint), ManifestJsonOptions));
            using (var receipt = new FileStream(manifest, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            { receipt.Write(manifestBytes); receipt.Flush(flushToDisk: true); }

            // A durable restore receipt exists before marking the opened file for deletion.
            byte disposition = 1;
            if (!Eligible() || !HasExactOpenedPath(handle, path) || !SetFileInformationByHandle(handle, 4, ref disposition, 1))
            { File.Delete(manifest); File.Delete(backup); return (PermanentDisposition.Inaccessible, null); }
            return (PermanentDisposition.Deleted, manifest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return (PermanentDisposition.Inaccessible, null); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        { return (PermanentDisposition.Retained, null); }
    }

    private static bool HasExactOpenedPath(SafeFileHandle handle, string expected)
    {
        var path = new StringBuilder(expected.Length + 16);
        var length = GetFinalPathNameByHandle(handle, path, (uint)path.Capacity, 0);
        return length > 0 && length < path.Capacity &&
            string.Equals(path.ToString(), @"\\?\" + expected, StringComparison.OrdinalIgnoreCase);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, LinkCount, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1838:Avoid StringBuilder parameters for P/Invokes",
        Justification = "GetFinalPathNameByHandleW writes a normalized path into a bounded mutable UTF-16 buffer before identity checks.")]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int type, ref byte info, uint size);
}
