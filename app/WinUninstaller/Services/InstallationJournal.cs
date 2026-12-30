using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;
using WinUninstaller.Models;

namespace WinUninstaller.Services;

internal sealed record MonitoredRegistration(string Key, string Name, string Publisher, string Version, string Root, long? LastWrite = null)
{
    internal static MonitoredRegistration? Capture(InstalledApp app, long? lastWrite = null)
    {
        if (app.Source != "Registry" || !UninstallBroker.IsRegistrationPath(app.RegistryKeyPath) || !Path.IsPathFullyQualified(app.InstallLocation)) return null;
        try
        {
            return new(app.RegistryKeyPath.ToUpperInvariant(), app.Name, app.Publisher, app.Version,
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(app.InstallLocation)).ToUpperInvariant(), lastWrite);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException) { return null; }
    }

    internal static MonitoredRegistration? ReadCurrent(string path)
    {
        try
        {
            if (RegistryDiscoveryService.ReadExactRegistration(path) is not { RegistrationGeneration: long generation } app) return null;
            return Capture(app, generation);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        { return null; }
    }
}

internal sealed record InstallationChange(string Kind, string Change, string Path, DateTimeOffset At, string Phase,
    string Association = "Observed", string? After = null, long Bytes = 0, int View = 0, string? Before = null,
    string Confidence = "Low", string Evidence = "Snapshot", int? ProcessId = null, DateTimeOffset? ProcessStartedAt = null,
    string? ValueName = null, DateTimeOffset? OperationCompletedAt = null, string? Artifact = null);

internal sealed record InstallationProcess(int Pid, int? ParentPid, string Image, DateTimeOffset StartedAt,
    DateTimeOffset? ExitedAt, string Role, string Evidence, string Confidence);

internal sealed record InstallationReport(string Id, string Root, string RegistryScope, string State, DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt, int BaselineFiles, int BaselineKeys, MonitoredRegistration? Registration,
    InstallationChange[] Changes, string[] Issues, InstallationProcess[]? Processes = null,
    string? Installer = null, string? CaptureMode = null, string? Outcome = null);

internal sealed class InstallationJournal(string dataDirectory)
{
    private const int MaximumReportBytes = 4 * 1024 * 1024;
    private string Folder => Path.Combine(dataDirectory, "InstallationMonitoring");
    internal const string EvidenceReason = "The installation log links this unchanged item to the exact former installation. Review only.";
    internal const string ProcessEvidenceReason = "The installer process tree touched this item and the final snapshot recorded it. Ownership is unverified. Review only.";
    internal const string ComEvidenceReason = "The recorded COM server still points to the former installation. Review only.";

    internal void Save(InstallationReport report)
    {
        if (report.Id is not { Length: 32 } || !Guid.TryParseExact(report.Id, "N", out _)) throw new InvalidDataException("Invalid installation report identity.");
        QueueProtectionService.EnsureBackupDirectory(Folder);
        if (!LocalPathWithoutLinks(Folder)) throw new IOException("The installation log directory is redirected.");
        var path = Path.Combine(Folder, report.Id + ".json");
        var pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, report);
                output.Flush(flushToDisk: true);
                if (output.Length > MaximumReportBytes) throw new IOException("The installation log exceeded the storage limit.");
            }
            File.Move(pending, path, overwrite: true);
        }
        finally { try { File.Delete(pending); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    internal InstallationReport[] Recent(Action<string>? reportError = null, int maximumFiles = 50) =>
        ReadReports(CancellationToken.None, maximumFiles, reportError).ToArray();

    private IEnumerable<InstallationReport> ReadReports(CancellationToken ct, int? maximumFiles = null,
        Action<string>? reportError = null, bool newestFirst = true)
    {
        if (ReadAttributes(Folder) is null) yield break;
        if (!LocalPathWithoutLinks(Folder)) throw new IOException("The installation log directory is redirected.");
        var files = new DirectoryInfo(Folder).EnumerateFiles("*.json");
        var ordered = maximumFiles is { } limit ? MostRecent(files, limit, file => file.LastWriteTimeUtc.Ticks, ct)
            : newestFirst ? files.OrderByDescending(file => file.LastWriteTimeUtc) : files;
        foreach (var file in ordered)
        {
            ct.ThrowIfCancellationRequested();
            InstallationReport? result = null;
            try
            {
                if (file.Length > MaximumReportBytes || (file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    !Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out _)) continue;
                using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (JsonSerializer.Deserialize<InstallationReport>(stream) is { Changes: not null, Issues: not null, Root: not null, RegistryScope: not null } report &&
                    report.Id + ".json" == file.Name && report.Changes.All(change => change is { Path.Length: > 0 and <= 760, Kind: not null, Change: not null }))
                    result = report.State is "Capturing" or "Monitoring" ? report with { State = "Interrupted" } : report;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            { reportError?.Invoke(ex.Message); }
            if (result is not null) yield return result;
        }
    }

    internal static IEnumerable<T> MostRecent<T>(IEnumerable<T> values, int limit, Func<T, long> timestamp, CancellationToken ct)
    {
        if (limit <= 0) return [];
        var newest = new PriorityQueue<T, (long Time, long Order)>();
        long order = 0;
        foreach (var value in values)
        {
            ct.ThrowIfCancellationRequested();
            var priority = (timestamp(value), -order++);
            if (newest.Count < limit) newest.Enqueue(value, priority);
            else newest.EnqueueDequeue(value, priority);
        }
        return newest.UnorderedItems.OrderByDescending(entry => entry.Priority).Select(entry => entry.Element);
    }

    internal int AddResidualEvidence(InstalledApp app, List<ResidualItem> items, CancellationToken ct, Action<string>? unavailable = null)
    {
        var identity = MonitoredRegistration.Capture(app, app.RegistrationLastWrite);
        if (identity is not { LastWrite: > 0 } || UninstallRegistration.Read(app.RegistryKeyPath).State != UninstallRegistration.Presence.Absent) return 0;
        var report = ReadReports(ct, reportError: unavailable).FirstOrDefault(log => MatchesRemoval(log, identity));
        if (report is null) return 0;
        var remainingHashBytes = 512L * 1024 * 1024;
        var verified = new List<ResidualItem>();
        HashSet<string>? reviewedFiles = null;
        foreach (var observation in report.Changes.Where(CanReviewObservation))
        {
            ct.ThrowIfCancellationRequested();
            var isFile = observation.Kind == "File";
            var path = observation.Path;
            try
            {
                if (isFile)
                {
                    // Keep the existing per-file approval from the ordinary install-directory scan.
                    if (!Within(path, identity.Root)) continue;
                    reviewedFiles ??= items.SelectMany(item => item.ReviewedFiles is { } files
                            ? files.Select(file => Path.GetFullPath(Path.Combine(item.Path, file.RelativePath)))
                            : item.Type == ResidualType.File && Path.IsPathFullyQualified(item.Path) ? [Path.GetFullPath(item.Path)] : [])
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    path = Path.GetFullPath(path);
                    if (reviewedFiles.Contains(path) || !LocalPathWithoutLinks(path) ||
                        ReadFile(path, ref remainingHashBytes, ct).Hash != observation.After) continue;
                    reviewedFiles.Add(path);
                }
                else
                {
                    if (observation.Kind != "Registry" || !InstallationScope.Valid(report.RegistryScope) ||
                        !InstallationScope.IsRegistryPathInScope(path, report.RegistryScope) ||
                        InstallationScope.ReadKey(path, observation.View, identity) is not { } current || current.Hash != observation.After ||
                        (observation.Association == "RegistrationLinked" && !current.Linked)) continue;
                    if (observation.View != 0) path += observation.View == 32 ? " [32-bit]" : " [64-bit]";
                }
                verified.Add(new() { Path = path, Type = isFile ? ResidualType.File : ResidualType.RegistryKey,
                    SizeBytes = isFile ? observation.Bytes : 0,
                    Reason = observation.Association == "ProcessCorroborated" ? ProcessEvidenceReason : EvidenceReason,
                    Confidence = observation.Association == "ProcessCorroborated" ? ConfidenceLevel.High : ConfidenceLevel.Medium,
                    EvidenceClass = observation.Association == "ProcessCorroborated" ? ResidualEvidenceClass.Confirmed : ResidualEvidenceClass.Probable });
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
            { unavailable?.Invoke(ex.Message); }
        }
        var checkedComKeys = new HashSet<(string Path, int View)>();
        foreach (var observation in report.Changes.Where(CanReviewComObservation))
        {
            ct.ThrowIfCancellationRequested();
            if (!checkedComKeys.Add((observation.Path.ToUpperInvariant(), observation.View))) continue;
            try
            {
                var user = observation.Path.StartsWith("HKCU\\", StringComparison.OrdinalIgnoreCase);
                using var hive = RegistryKey.OpenBaseKey(user ? RegistryHive.CurrentUser : RegistryHive.LocalMachine, observation.View switch
                {
                    32 => RegistryView.Registry32, 64 => RegistryView.Registry64, _ => RegistryView.Default
                });
                using var key = hive.OpenSubKey(observation.Path[5..]);
                if (key is null || !ResidualPathOwnership.ComServerClaimsRoot(identity.Root, observation.Path,
                    key.GetValue("") as string, key.GetValue("CodeBase") as string)) continue;
                var suffix = observation.View switch { 32 => " [32-bit]", 64 => " [64-bit]", _ => "" };
                verified.Add(new() { Path = observation.Path + suffix, Type = ResidualType.RegistryKey,
                    Confidence = ConfidenceLevel.Medium, Reason = ComEvidenceReason });
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
            { unavailable?.Invoke(ex.Message); }
        }
        if (UninstallRegistration.Read(app.RegistryKeyPath).State != UninstallRegistration.Presence.Absent) return 0;
        foreach (var item in verified)
        {
            var existing = items.FirstOrDefault(candidate => candidate.Type == item.Type &&
                (candidate.Path.Equals(item.Path, StringComparison.OrdinalIgnoreCase) || item.Type == ResidualType.RegistryKey &&
                    item.Path.StartsWith("HKCU\\", StringComparison.OrdinalIgnoreCase) &&
                    candidate.Path.Equals(item.Path + (Environment.Is64BitOperatingSystem ? " [64-bit]" : " [32-bit]"), StringComparison.OrdinalIgnoreCase)));
            if (existing is null) items.Add(item);
            else if (!existing.CanClean)
            {
                existing.Reason = item.Reason;
                existing.Confidence = item.Confidence;
                if (existing.EvidenceClass is ResidualEvidenceClass.Probable or ResidualEvidenceClass.Uncertain) existing.EvidenceClass = item.EvidenceClass;
            }
        }
        return verified.Count;
    }

    internal static bool CanReviewObservation(InstallationChange change) =>
        change.Phase == "After" && change.Change == "Created" && change.After is not null &&
        (change.Association == "RegistrationLinked" ||
            (change is { Association: "ProcessCorroborated", Evidence: "SnapshotAndEtw", Confidence: "Medium",
                ProcessId: > 0, ProcessStartedAt: not null }));

    internal static bool CanReviewComObservation(InstallationChange change) => change is
        { Kind: "RegistryEvent", Change: "ValueSet", Phase: "During", Association: "ProcessObserved", Evidence: "EtwRegistryOperation",
            Confidence: "High", Artifact: "ComRegistration", ProcessId: > 0, ProcessStartedAt: not null } &&
        (change.View is 32 or 64 || change.View == 0 && change.Path.StartsWith("HKCU\\", StringComparison.OrdinalIgnoreCase)) &&
        (change.ValueName == "" || string.Equals(change.ValueName, "CodeBase", StringComparison.OrdinalIgnoreCase)) &&
        change.At >= change.ProcessStartedAt && InstallationActivity.RegistryArtifact(change.Path) == "ComRegistration";

    internal void MarkLoggedApps(IEnumerable<InstalledApp> apps, CancellationToken ct)
    {
        var registrations = ReadReports(ct, newestFirst: false).Where(report => report.State == "Completed" &&
            report.Registration is { LastWrite: > 0 } identity && SamePath(report.Root, identity.Root))
            .Select(report => report.Registration!).ToLookup(identity => identity.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var app in apps)
        {
            ct.ThrowIfCancellationRequested();
            app.IsLogged = MonitoredRegistration.Capture(app) is { } candidate &&
                registrations.Contains(candidate.Key) &&
                MonitoredRegistration.ReadCurrent(candidate.Key) is { } current &&
                (current with { LastWrite = null }) == candidate &&
                registrations[candidate.Key].Contains(current);
        }
    }

    internal static bool MatchesRemoval(InstallationReport report, MonitoredRegistration identity) =>
        identity.LastWrite > 0 && report.State == "Completed" && report.Registration == identity && SamePath(report.Root, identity.Root);

    internal static (string? Hash, long Bytes, long LastWrite) ReadFile(string path, ref long hashBudget, CancellationToken ct)
    {
        var info = new FileInfo(path);
        var bytes = info.Length;
        var lastWrite = info.LastWriteTimeUtc.Ticks;
        if (bytes > 64L * 1024 * 1024 || bytes > hashBudget) return (null, bytes, lastWrite);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length != bytes) throw new IOException("File changed during capture.");
        hashBudget -= bytes;
        ct.ThrowIfCancellationRequested();
        var hash = Convert.ToHexString(SHA256.HashData(file));
        ct.ThrowIfCancellationRequested();
        if (File.GetLastWriteTimeUtc(path).Ticks != lastWrite) throw new IOException("File changed during capture.");
        return (hash, bytes, lastWrite);
    }

    internal static bool SamePath(string? left, string? right) => Path.IsPathFullyQualified(left ?? "") &&
        Path.IsPathFullyQualified(right ?? "") && Path.TrimEndingDirectorySeparator(Path.GetFullPath(left!))
            .Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(right!)), StringComparison.OrdinalIgnoreCase);

    internal static bool Within(string path, string root) => Path.IsPathFullyQualified(path) &&
        Path.GetFullPath(path).StartsWith(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern uint GetFileAttributesW(string path);

    internal static FileAttributes? ReadAttributes(string path)
    {
        var attributes = GetFileAttributesW(path);
        return InterpretAttributes(attributes, attributes == uint.MaxValue ? System.Runtime.InteropServices.Marshal.GetLastPInvokeError() : 0, path);
    }

    internal static FileAttributes? InterpretAttributes(uint attributes, int error, string path)
    {
        if (attributes != uint.MaxValue) return (FileAttributes)attributes;
        if (error is 2 or 3) return null;
        var cause = new System.ComponentModel.Win32Exception(error);
        if (error == 5) throw new UnauthorizedAccessException(path, cause);
        throw new IOException(path + ": " + cause.Message, cause);
    }

    internal static bool LocalPathWithoutLinks(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
            if (ReadAttributes(current) is not { } attributes || (attributes & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }
}
