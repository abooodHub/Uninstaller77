using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using WinUninstaller.Models;

namespace WinUninstaller.Services;

/// <summary>Conservative review and reversible cleanup of a former install directory.</summary>
public partial class ResidualScanService
{
    internal InstallationJournal? Installations { get; set; }
    public sealed record ScanProgress(string Stage, int ScannedLocations, ResidualInstallFolderState? InstallFolder = null,
        string? UnavailableReason = null);
    private sealed class ForwardProgress(Action<ScanProgress> report) : IProgress<ScanProgress>
    { public void Report(ScanProgress value) => report(value); }
    public record CleanResult(bool Success, int CleanedCount, long CleanedBytes, string? BackupPath, List<string> Errors);
    public record RestoreResult(bool Success, string Message);
    private sealed record QuarantineManifest(string OriginalPath, string QuarantinePath, string AppName,
        DateTimeOffset CreatedUtc, string? Kind = null, string? Sha256 = null);
    private static readonly JsonSerializerOptions ManifestJsonOptions = new() { WriteIndented = true };

    private static readonly StringComparison PathComparison = StringComparison.OrdinalIgnoreCase;
    private static readonly string[] ProtectedRoots =
    [
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
    ];
    private static readonly string[] ProtectedTrees =
    [
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
        Environment.GetFolderPath(Environment.SpecialFolder.Favorites),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonMusic),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonPictures),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonVideos),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "OneDrive"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinUninstaller"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Uninstaller 77"),
        AppContext.BaseDirectory
    ];

    public Task<ResidualScanResult> ScanResidualsAsync(InstalledApp app, IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default) => ScanResidualsAsync(app, progress, false, ct);

    public async Task<ResidualScanResult> ScanResidualsAsync(InstalledApp app, IProgress<ScanProgress>? progress,
        bool deep, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return new(ResidualScanState.Cancelled, []);
        if ((app.Source == "MSIX" || app.InstallerType == InstallType.Msix) &&
            string.IsNullOrWhiteSpace(app.PackageFamilyName))
            return new(ResidualScanState.Unsupported, [], "Package identity was not recorded.", Deep: deep);
        if (string.IsNullOrWhiteSpace(app.RegistryKeyPath) && string.IsNullOrWhiteSpace(app.PackageFamilyName))
            return new(ResidualScanState.NotScanned, [], "No recorded installation identity.", Deep: deep);
        var locations = 0;
        var folderState = ResidualInstallFolderState.NotChecked;
        var unavailable = new List<string>();
        var measuredProgress = new ForwardProgress(value =>
        {
            locations = value.ScannedLocations;
            folderState = value.InstallFolder ?? folderState;
            if (!string.IsNullOrWhiteSpace(value.UnavailableReason) && unavailable.Count < 32)
                unavailable.Add(value.Stage + ": " + value.UnavailableReason);
            progress?.Report(value);
        });
        try
        {
            var items = await Task.Run(() =>
            {
                var found = CollectResiduals(app, ct, measuredProgress);
                AddExpandedInformationalMatches(app, found, measuredProgress, locations, deep, ct);
                try
                {
                    if (Installations?.AddResidualEvidence(app, found, ct, reason => { if (unavailable.Count < 32) unavailable.Add(reason); }) > 0)
                        measuredProgress.Report(new("Checking recorded installation changes", locations + 1));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
                { measuredProgress.Report(new("Checking recorded installation changes", locations, UnavailableReason: ex.GetType().Name)); }
                foreach (var item in found.Where(item => item.Type == ResidualType.Directory &&
                    item.EvidenceClass is not (ResidualEvidenceClass.Shared or ResidualEvidenceClass.Protected)))
                    MeasureContents(item, ct);
                return found;
            }, ct);
            if (locations == 0) return new(ResidualScanState.NotScanned, [], "No supported locations were checked.", InstallFolder: folderState,
                Deep: deep, UnavailableScopes: unavailable);
            return new(items.Count == 0 ? ResidualScanState.CompletedNoFindings : ResidualScanState.CompletedWithFindings, items,
                ScannedLocations: locations, InstallFolder: folderState, Deep: deep, UnavailableScopes: unavailable);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return new(ResidualScanState.Cancelled, [], ScannedLocations: locations, Deep: deep, UnavailableScopes: unavailable); }
        catch (Exception ex) { return new(ResidualScanState.Failed, [], ex.Message, locations, folderState, deep, unavailable); }
    }

    protected virtual List<ResidualItem> CollectResiduals(InstalledApp app, CancellationToken ct, IProgress<ScanProgress>? progress)
    {
        ct.ThrowIfCancellationRequested();
        var result = new List<ResidualItem>();
        var locations = 0;
        var folderState = InspectInstallFolder(app.InstallLocation, app, out var evidenceClass, ct);
        if (folderState is ResidualInstallFolderState.Checked or ResidualInstallFolderState.Missing) locations++;
        progress?.Report(new("Checking former install directory", locations,
            folderState == ResidualInstallFolderState.Checked ? ResidualInstallFolderState.NotChecked : folderState,
            folderState == ResidualInstallFolderState.Restricted ? "Path, registration, sharing, or access could not be verified." : null));
        if (folderState == ResidualInstallFolderState.Checked)
        {
            try
            {
                var files = UnregisteredAppService.Snapshot(app.InstallLocation, ct);
                if (files.Length > 0) result.Add(new ResidualItem
                {
                    Type = ResidualType.Directory, Path = Path.GetFullPath(app.InstallLocation),
                    SizeBytes = files.Sum(file => file.Bytes), Confidence = ConfidenceLevel.Medium,
                    EvidenceClass = evidenceClass,
                    Reason = "Former install location; review contents and shared use before moving to quarantine.",
                    ReviewedFingerprint = UnregisteredAppService.Fingerprint(files), ReviewedFiles = files,
                    CanClean = true, IsSelected = false
                });
                progress?.Report(new("Checking former install directory", locations, ResidualInstallFolderState.Checked));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                progress?.Report(new("Checking former install directory", locations, ResidualInstallFolderState.Restricted, ex.GetType().Name));
                result.Add(new ResidualItem
                {
                    Type = ResidualType.Directory, Path = Path.GetFullPath(app.InstallLocation), Confidence = ConfidenceLevel.Low,
                    EvidenceClass = ResidualEvidenceClass.Protected,
                    Reason = "The former install directory could not be verified for quarantine.",
                    CanClean = false, IsSelected = false
                });
            }
        }
        else if (folderState == ResidualInstallFolderState.Restricted && Path.IsPathFullyQualified(app.InstallLocation))
        {
            result.Add(new ResidualItem { Type = ResidualType.Directory, Path = app.InstallLocation, EvidenceClass = evidenceClass,
                Confidence = ConfidenceLevel.Low, Reason = "The recorded install directory is unavailable for cleanup." });
        }
        return result;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "The instance method remains on the residual service contract so tests and callers can use one injected service boundary.")]
    public async Task<CleanResult> CleanResidualsAsync(
        List<ResidualItem> items, InstalledApp app, bool backupRegistry = true,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            var selected = items.Where(i => i.IsSelected).ToList();
            if (selected.Count == 0) return new CleanResult(true, 0, 0, null, []);
            var errors = new List<string>();
            var cleaned = 0;
            long bytes = 0;
            string? backup = null;

            foreach (var item in selected)
            {
                ct.ThrowIfCancellationRequested();
                if (item.Type != ResidualType.Directory ||
                    !item.CanClean || RestrictedEvidence(item) || item.ReviewedFingerprint is null ||
                    !SamePath(item.Path, app.InstallLocation) ||
                    !IsEligibleInstallDirectory(item.Path, app))
                {
                    errors.Add($"Refused unverified or shared item: {item.Path}");
                    continue;
                }

                try
                {
                    var backupRoot = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "WinUninstaller", "Quarantine");
                    if (HasReparsePointInPath(Path.GetDirectoryName(backupRoot)!) ||
                        Directory.Exists(backupRoot) && HasReparsePointInPath(backupRoot))
                        throw new IOException("The quarantine folder is redirected.");
                    Directory.CreateDirectory(backupRoot);
                    var destination = Path.Combine(backupRoot, Guid.NewGuid().ToString("N"));
                    var files = UnregisteredAppService.Snapshot(item.Path, ct);
                    if (UnregisteredAppService.Fingerprint(files) != item.ReviewedFingerprint)
                        throw new IOException("The reviewed directory changed. Scan again before moving it to quarantine.");
                    var manifest = new QuarantineManifest(item.Path, destination, app.Name, DateTimeOffset.UtcNow,
                        "Directory", item.ReviewedFingerprint);
                    var manifestPath = destination + ".json";
                    File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, ManifestJsonOptions));
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!IsEligibleInstallDirectory(item.Path, app)) throw new IOException("The reviewed directory ownership changed.");
                        UnregisteredAppService.MoveVerified(item.Path, destination, item.ReviewedFingerprint);
                    }
                    catch
                    {
                        if (Directory.Exists(destination)) backup = manifestPath;
                        else File.Delete(manifestPath);
                        throw;
                    }
                    backup = manifestPath;
                    cleaned++;
                    bytes += files.Sum(file => file.Bytes);
                    progress?.Report($"Moved to quarantine: {item.Path}");
                }
                catch (Exception ex)
                {
                    errors.Add($"Could not move {item.Path}: {ex.Message}");
                }
            }

            return new CleanResult(errors.Count == 0, cleaned, bytes, backup, errors);
        }, ct);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "The instance method remains on the residual service contract so tests and callers can use one injected service boundary.")]
    public Task<RestoreResult> RestoreQuarantinedAsync(string manifestPath, CancellationToken ct = default) =>
        RestoreQuarantinedAsync(manifestPath, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WinUninstaller", "Quarantine"), ct);

    internal static Task<RestoreResult> RestoreQuarantinedAsync(string manifestPath, string backupDirectory, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                var root = Path.GetFullPath(backupDirectory);
                var fullManifest = Path.GetFullPath(manifestPath);
                if (!IsWithin(fullManifest, root) || !fullManifest.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                    HasReparsePointInPath(fullManifest) || new FileInfo(fullManifest).Length > 16_384)
                    return new RestoreResult(false, "Manifest is outside the quarantine folder.");
                if (BrokenRegistrationReview.IsReceiptPath(fullManifest, root)) return BrokenRegistrationReview.Restore(fullManifest, root);
                var manifest = JsonSerializer.Deserialize<QuarantineManifest>(File.ReadAllText(fullManifest));
                if (manifest?.Kind is "RegistryKey" or "RegistryValue")
                    return RegistryResidualCleanupService.Restore(fullManifest);
                if (manifest == null || !SamePath(manifest.QuarantinePath, fullManifest[..^5]) ||
                    !IsWithin(manifest.QuarantinePath, root) ||
                    !Path.IsPathFullyQualified(manifest.OriginalPath) ||
                    Directory.Exists(manifest.OriginalPath) || File.Exists(manifest.OriginalPath) ||
                    IsReservedPath(manifest.OriginalPath) ||
                    ProtectedRoots.Any(p => SamePath(p, manifest.OriginalPath)))
                    return new RestoreResult(false, "Manifest or restore target is unsafe or already occupied.");
                var parent = Path.GetDirectoryName(manifest.OriginalPath);
                if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent) || HasReparsePointInPath(parent))
                    return new RestoreResult(false, "Restore parent is unavailable or is a reparse point.");
                if (manifest.Kind == "ResidualFile")
                {
                    if (!File.Exists(manifest.QuarantinePath) || HasReparsePointInPath(manifest.QuarantinePath) ||
                        string.IsNullOrWhiteSpace(manifest.Sha256) ||
                        UnregisteredAppService.FileDigest(manifest.QuarantinePath, ct) != manifest.Sha256)
                        return new RestoreResult(false, "Residual file backup failed identity verification.");
                    File.Move(manifest.QuarantinePath, manifest.OriginalPath);
                    return CompleteRestore(fullManifest, manifest.OriginalPath);
                }
                if (manifest.Kind == "Shortcut")
                {
                    if (!IsDesktopShortcutLocation(manifest.OriginalPath) || !File.Exists(manifest.QuarantinePath) ||
                        HasReparsePointInPath(manifest.QuarantinePath) ||
                        new FileInfo(manifest.QuarantinePath).Length > 1024 * 1024 ||
                        string.IsNullOrWhiteSpace(manifest.Sha256) ||
                        UnregisteredAppService.FileDigest(manifest.QuarantinePath, ct) != manifest.Sha256)
                        return new RestoreResult(false, "Shortcut backup failed identity verification.");
                    File.Move(manifest.QuarantinePath, manifest.OriginalPath);
                    return CompleteRestore(fullManifest, manifest.OriginalPath);
                }
                if (manifest.Kind is not (null or "Directory") || !Directory.Exists(manifest.QuarantinePath) ||
                    ProtectedTrees.Any(path => Path.IsPathFullyQualified(path) && Overlaps(path, manifest.OriginalPath)) ||
                    HasReparsePointInPath(manifest.QuarantinePath))
                    return new RestoreResult(false, "Manifest or directory backup is invalid.");
                var fingerprint = UnregisteredAppService.Fingerprint(UnregisteredAppService.Snapshot(manifest.QuarantinePath, ct));
                if (manifest.Kind == "Directory" && fingerprint != manifest.Sha256)
                    return new RestoreResult(false, "Directory backup failed identity verification.");
                UnregisteredAppService.MoveVerified(manifest.QuarantinePath, manifest.OriginalPath, fingerprint);
                return CompleteRestore(fullManifest, manifest.OriginalPath);
            }
            catch (Exception ex) { return new RestoreResult(false, ex.Message); }
        }, ct);

    internal static RestoreResult CompleteRestore(string receipt, string destination)
    {
        try { File.Delete(receipt); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return new(true, $"Restored to {destination}. Could not retire the backup receipt: {ex.Message}"); }
        return new(true, $"Restored to {destination}");
    }

    public static bool IsEligibleInstallDirectory(string? path, InstalledApp app) =>
        InspectInstallFolder(path, app, out _) == ResidualInstallFolderState.Checked;

    private static ResidualInstallFolderState InspectInstallFolder(string? path, InstalledApp app,
        out ResidualEvidenceClass evidenceClass, CancellationToken token = default)
    {
        evidenceClass = ResidualEvidenceClass.Protected;
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return ResidualInstallFolderState.NotRecorded;
            if (!Path.IsPathFullyQualified(path) || IsReservedPath(path)) return ResidualInstallFolderState.Restricted;
            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
            // Avoid short-name aliases and Win32 normalization of trailing dots/spaces.
            if (full.Split(Path.DirectorySeparatorChar).Any(part => part.Contains('~') || part.EndsWith('.') || part.EndsWith(' ')) ||
                ProtectedRoots.Any(root => !string.IsNullOrWhiteSpace(root) && SamePath(full, root)) ||
                ProtectedTrees.Any(root => Path.IsPathFullyQualified(root) && Overlaps(full, Path.GetFullPath(root))) ||
                string.IsNullOrWhiteSpace(app.RegistryKeyPath) || !SamePath(full, app.InstallLocation) || ResidualRuleEngine.RequiresReviewOnly(app) ||
                UninstallRegistration.Read(app.RegistryKeyPath).State != UninstallRegistration.Presence.Absent)
                return ResidualInstallFolderState.Restricted;
            // Check ancestors before touching the recorded path to avoid following a redirect.
            var ancestors = new Stack<DirectoryInfo>();
            for (var directory = new DirectoryInfo(full); directory is not null; directory = directory.Parent)
                ancestors.Push(directory);
            foreach (var directory in ancestors)
            {
                var attributes = File.GetAttributes(directory.FullName);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    return ResidualInstallFolderState.Restricted;
            }

            if (ResidualPathOwnership.HasConflictingReference(full, app.RegistryKeyPath, token))
            {
                evidenceClass = ResidualEvidenceClass.Shared;
                return ResidualInstallFolderState.Restricted;
            }
            evidenceClass = ResidualEvidenceClass.Probable;
            return ResidualInstallFolderState.Checked;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return ResidualInstallFolderState.Missing; }
        catch { return ResidualInstallFolderState.Restricted; }
    }

    private static bool IsWithin(string child, string parent) =>
        child.StartsWith(parent.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, PathComparison);

    private static bool Overlaps(string left, string right)
    {
        left = Path.TrimEndingDirectorySeparator(left);
        right = Path.TrimEndingDirectorySeparator(right);
        return SamePath(left, right) || IsWithin(left, right) || IsWithin(right, left);
    }

    private static bool IsReservedPath(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        var root = Path.GetPathRoot(full);
        if (full.StartsWith(@"\\", StringComparison.Ordinal) ||
            string.Equals(full, root?.TrimEnd(Path.DirectorySeparatorChar), PathComparison)) return true;
        foreach (var segment in new[] { "Windows", "Common Files", "WindowsApps", "Microsoft Shared" })
            if (full.Contains("\\" + segment + "\\", PathComparison) ||
                full.EndsWith("\\" + segment, PathComparison)) return true;
        return false;
    }

    private static bool SamePath(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        return string.Equals(Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar), PathComparison);
    }

    private static bool HasReparsePointInPath(string path)
    {
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) return true;
        return false;
    }

}
