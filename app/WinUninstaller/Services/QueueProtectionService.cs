using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using WinUninstaller.Models;

namespace WinUninstaller.Services;

internal sealed record ProtectionStep(string Status, string Reason = "", long? RestoreSequence = null);
internal sealed record RegistryBackup(string App, ProtectionStep Result, string? File = null);
internal sealed record QueueProtectionReport(ProtectionStep Restore, RegistryBackup[] Backups, string? PointName = null)
{
    public string? Decision { get; init; }
    internal string RestoreText(string language) => Text(Restore, language);
    internal bool RestoreUnresolved => Restore.Reason is "Pending" or "Unverified" || Restore.Status == "Succeeded" && Restore.RestoreSequence is not > 0;
    internal bool HasFailure => Restore.Status == "Failed" || Backups.Any(item => item.Result.Status == "Failed");

    internal string RegistryText(string language)
    {
        var succeeded = Backups.Count(item => item.Result.Status == "Succeeded");
        var failed = Backups.Count(item => item.Result.Status == "Failed");
        var disabled = Backups.Length - succeeded - failed;
        return string.Format(System.Globalization.CultureInfo.CurrentCulture,
            UiStrings.Get(language, "protectionExportCounts"), succeeded, failed, disabled);
    }

    internal string Details(string language) => string.Join(Environment.NewLine, new[] { PointName, Decision is null ? null : UiStrings.Get(language, "protectionDecision" + Decision),
        Restore.RestoreSequence is long sequence ? FormattableString.Invariant($"System Restore #{sequence}") : null }.Where(name => name is not null).Concat(Backups.Select(item =>
        $"{item.App} — {Text(item.Result, language)}{(item.File is null ? "" : Environment.NewLine + item.File)}")));

    private static string Text(ProtectionStep step, string language) => UiStrings.Get(language, "protection" + step.Status) +
        (string.IsNullOrEmpty(step.Reason) ? "" : " — " + UiStrings.Get(language, "protectionReason" + step.Reason));

    internal static QueueProtectionReport? Read(string notes)
    {
        try
        {
            var report = JsonSerializer.Deserialize<QueueProtectionReport>(notes);
            return report?.Restore is not null && report.Backups is not null && report.Backups.All(item => item?.Result is not null) ? report : null;
        }
        catch (JsonException) { return null; }
    }
}

internal sealed class QueueProtectionService(string historyDirectory,
    Func<string, Task<ProtectionStep>>? createRestore = null, Func<string, string, Task<bool>>? export = null,
    Func<string, Task<ProtectionStep>>? verifyRestore = null, TimeSpan? restoreWait = null)
{
    private readonly Func<string, Task<ProtectionStep>> _createRestore = createRestore ?? CreateRestorePointAsync;
    private readonly Func<string, Task<ProtectionStep>> _verifyRestore = verifyRestore ?? VerifyRestorePointAsync;
    private readonly object _attemptLock = new();
    private (string Name, ProtectionStep Step)? _verified;
    private Task<ProtectionStep>? _worker;
    private string? _workerName;
    private bool _needsObservation;
    private readonly Func<string, string, Task<bool>> _export = export ?? ExportRegistryAsync;

    internal async Task<QueueProtectionReport> PrepareAsync(string queueId, DateTimeOffset started, IReadOnlyList<InstalledApp> apps,
        bool enabled, Func<bool> stopRequested)
    {
        if (!Guid.TryParseExact(queueId, "N", out var queueIdentity)) throw new ArgumentException("Invalid queue identity.", nameof(queueId));
        var reason = enabled ? "Stopped" : "SettingOff";
        var restore = new ProtectionStep("Disabled", reason);
        string? pointName = null;
        if (enabled && !stopRequested())
        {
            pointName = FormattableString.Invariant($"U77 {started:yyyyMMdd} ({apps.Count}) {queueIdentity:N}");
            try { restore = await TrackRestoreAsync(pointName); }
            catch (Exception ex) { Debug.WriteLine(ex); restore = new("Failed", "Unavailable"); }
        }

        var backups = new RegistryBackup[apps.Count];
        var folder = Path.Combine(historyDirectory, "RegistryBackups", queueId);
        for (var index = 0; index < apps.Count; index++)
        {
            var app = apps[index];
            if (!enabled || stopRequested()) backups[index] = new(app.Name, new("Disabled", reason));
            else if (app.Source == "MSIX" || app.InstallerType == InstallType.Msix)
                backups[index] = new(app.Name, new("Disabled", "NoRegistryBranch"));
            else if (!UninstallBroker.IsRegistrationPath(app.RegistryKeyPath))
                backups[index] = new(app.Name, new("Failed", "InvalidRegistryBranch"));
            else
            {
                var file = Path.Combine(folder, FormattableString.Invariant($"{index + 1:D4}.reg"));
                try
                {
                    EnsureBackupDirectory(folder);
                    backups[index] = await _export(app.RegistryKeyPath, file)
                        ? new(app.Name, new("Succeeded"), file) : new(app.Name, new("Failed", "ExportFailed"));
                }
                catch (Exception ex) { Debug.WriteLine(ex); backups[index] = new(app.Name, new("Failed", "ExportFailed")); }
            }
        }
        return new(restore, backups, pointName);
    }

    internal async Task<QueueProtectionReport> ResolveRestoreAsync(QueueProtectionReport report,
        Func<QueueProtectionReport, Task<string>> ask, Func<bool> stopped)
    {
        while (report.PointName is not null && !stopped())
        {
            if (report.Restore.Status == "Succeeded")
            {
                if (report.Restore.RestoreSequence is > 0) break;
                report = report with { Restore = new("Failed", "Unverified") };
            }
            var choice = await ask(report);
            if (stopped() || choice != "Retry")
                return report with { Decision = !stopped() && choice == "Continue" && !report.RestoreUnresolved ? "Continue" : "Cancel" };

            ProtectionStep retry;
            try { retry = await TrackRestoreAsync(report.PointName, report.RestoreUnresolved); }
            catch (Exception ex) { Debug.WriteLine(ex); retry = new("Failed", "Unavailable"); }
            report = report with { Restore = retry };
        }
        return report;
    }

    // A deadline applies to the UI wait, never to ownership of the running Windows helper.
    internal async Task<ProtectionStep> TrackRestoreAsync(string name, bool verifyOnly = false)
    {
        string target;
        Task<ProtectionStep> worker;
        lock (_attemptLock)
        {
            if (_workerName is null && _verified is { } verified && verified.Name == name) return verified.Step;
            if (verifyOnly && _worker is { IsCompleted: false }) return new("Failed", "Pending");
            target = _workerName ?? name;
            _workerName = target;
            worker = _worker ??= StartWorker(target, _needsObservation || verifyOnly);
        }
        ProtectionStep result;
        try { result = await worker.WaitAsync(restoreWait ?? TimeSpan.FromSeconds(90)); }
        catch (TimeoutException) when (!worker.IsCompleted) { return new("Failed", "Pending"); }
        catch (Exception ex) { Debug.WriteLine(ex); result = new("Failed", "Unverified"); }
        var unresolved = result.Reason is "Unverified" or "Pending" || result.Status == "Succeeded" && result.RestoreSequence is not > 0;
        lock (_attemptLock)
        {
            if (_worker == worker)
            {
                _worker = null;
                _needsObservation = unresolved;
                if (!unresolved)
                {
                    _workerName = null;
                    if (result.Status == "Succeeded") _verified = (target, result);
                }
            }
        }
        if (unresolved) return new("Failed", result.Reason == "Pending" ? "Pending" : "Unverified");
        // A point obtained for a cancelled queue cannot authorize another queue.
        return target == name ? result : new("Failed", "PreviousFinished");
    }

    private Task<ProtectionStep> StartWorker(string target, bool observe)
    {
        try { return observe ? _verifyRestore(target) : _createRestore(target); }
        catch (Exception ex) { return Task.FromException<ProtectionStep>(ex); }
    }

    internal static void EnsureBackupDirectory(string path)
    {
        var directory = new DirectoryInfo(path);
        for (var parent = directory; parent is not null; parent = parent.Parent)
        {
            if (parent.Exists && parent.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("The registry backup path contains a reparse point.");
        }
        directory.Create();
    }

    private static Task<ProtectionStep> CreateRestorePointAsync(string description) => RunRestoreHelperAsync(description, false);
    private static Task<ProtectionStep> VerifyRestorePointAsync(string description) => RunRestoreHelperAsync(description, true);

    internal const string RestoreMarkerPattern = @"\A(?:U77 [0-9]{8} \([0-9]{1,10}\) [0-9a-f]{32}|U77 [0-9]{8}-[0-9]{6} \([0-9]{1,10}\) [0-9a-f]{8}|Uninstaller 77 [0-9: +()-]+[0-9a-f]{32})\z";

    private static async Task<ProtectionStep> RunRestoreHelperAsync(string description, bool verifyOnly)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            var marker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WinUninstaller", "History", "restore-request.pending");
            return new("Failed", verifyOnly || File.Exists(marker) ? "Unverified" : "Permission");
        }

        // Observe the uniquely named point after creation. A zero exit can also mean Windows skipped creation.
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $description = '{{description.Replace("'", "''")}}'
            $verifyOnly = {{(verifyOnly ? "$true" : "$false")}}
            $creating = $false
            $lock = [Threading.Mutex]::new($false, 'Global\Uninstaller77-RestorePointWorker')
            $owned = $false
            try {
                try { $owned = $lock.WaitOne(0) } catch [Threading.AbandonedMutexException] { $owned = $true }
                if (-not $owned) { 'Pending'; exit }
                # Reconcile a previous helper, including after the desktop process has restarted.
                $folder = [IO.Path]::Combine([Environment]::GetFolderPath('LocalApplicationData'), 'WinUninstaller', 'History')
                for ($dir = [IO.DirectoryInfo]::new($folder); $null -ne $dir; $dir = $dir.Parent) {
                    if ($dir.Exists -and ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) { 'Unverified'; exit }
                }
                $marker = [IO.Path]::Combine($folder, 'restore-request.pending')
                if ([IO.File]::Exists($marker)) {
                    $creating = $true
                    $file = [IO.FileInfo]::new($marker)
                    if ($file.Length -gt 512 -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) { 'Unverified'; exit }
                    $previous = [IO.File]::ReadAllText($marker)
                    if ($previous -cnotmatch '{{RestoreMarkerPattern}}') { 'Unverified'; exit }
                    $observed = @(Get-CimInstance -Namespace root/default -ClassName SystemRestore | Where-Object { $_.Description -ceq $previous })
                    if ($observed.Count -gt 1 -or ($observed.Count -eq 1 -and [long]$observed[0].SequenceNumber -le 0)) { 'Unverified'; exit }
                    if ($observed.Count -eq 0) { 'Unverified'; exit }
                    [IO.File]::Delete($marker)
                    $creating = $false
                    if ($previous -ceq $description -and $observed.Count -eq 1) { 'Created:' + $observed[0].SequenceNumber; exit }
                }
                $existing = @(Get-CimInstance -Namespace root/default -ClassName SystemRestore | Where-Object { $_.Description -ceq $description })
                if ($existing.Count -eq 1 -and [long]$existing[0].SequenceNumber -gt 0) { 'Created:' + $existing[0].SequenceNumber; exit }
                if ($existing.Count -gt 0) { 'Unverified'; exit }
                if ($verifyOnly) { 'NotCreated'; exit }
                $settings = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore'
                $policy = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\SystemRestore'
                if ((Get-ItemProperty $policy -Name DisableSR -ErrorAction SilentlyContinue).DisableSR -eq 1 -or
                    (Get-ItemProperty $settings -Name DisableSR -ErrorAction SilentlyContinue).DisableSR -eq 1) { 'ProtectionOff'; exit }
                $minutes = (Get-ItemProperty $settings -Name SystemRestorePointCreationFrequency -ErrorAction SilentlyContinue).SystemRestorePointCreationFrequency
                if ($null -eq $minutes) { $minutes = 1440 }
                $latest = Get-CimInstance -Namespace root/default -ClassName SystemRestore | Sort-Object SequenceNumber -Descending | Select-Object -First 1
                $priorSequence = if ($latest) { [long]$latest.SequenceNumber } else { 0 }
                if ($minutes -gt 0 -and $latest) {
                    $created = $latest.CreationTime
                    if ($created -is [string]) { $created = [System.Management.ManagementDateTimeConverter]::ToDateTime($created) }
                    if ($created -gt (Get-Date).AddMinutes(-$minutes)) { 'RateLimit'; exit }
                }
                [IO.Directory]::CreateDirectory($folder) | Out-Null
                $creating = $true
                $stream = [IO.File]::Open($marker, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
                try {
                    $bytes = [Text.Encoding]::UTF8.GetBytes($description)
                    $stream.Write($bytes, 0, $bytes.Length)
                    $stream.Flush($true)
                } finally { $stream.Dispose() }
                Checkpoint-Computer -Description $description -RestorePointType APPLICATION_UNINSTALL -WarningAction SilentlyContinue | Out-Null
                $points = @(Get-CimInstance -Namespace root/default -ClassName SystemRestore | Where-Object {
                    $_.Description -ceq $description -and [long]$_.SequenceNumber -gt $priorSequence
                })
                if ($points.Length -eq 1) { [IO.File]::Delete($marker); 'Created:' + $points[0].SequenceNumber }
                elseif ($points.Length -eq 0) {
                    # The synchronous checkpoint call returned, and its subsequent inventory completed.
                    [IO.File]::Delete($marker)
                    'NotCreated'
                } else { 'Unverified' }
            } catch {
                if ($creating -or $verifyOnly) { 'Unverified' }
                elseif ($_.Exception -is [UnauthorizedAccessException] -or $_.Exception.HResult -eq -2147024891 -or $_.CategoryInfo.Category -eq 'PermissionDenied') { 'Permission' }
                elseif ($_.Exception.HResult -eq -2147023838 -or $_.FullyQualifiedErrorId -match 'SystemRestore.*Disabled') { 'ProtectionOff' }
                elseif ($_.FullyQualifiedErrorId -match 'SystemRestore.*(Frequency|Throttl)') { 'RateLimit' }
                else { 'Unavailable' }
            } finally { if ($owned) { $lock.ReleaseMutex() }; $lock.Dispose() }
            """;
        using var process = Start(@"WindowsPowerShell\v1.0\powershell.exe", "-NoProfile", "-NonInteractive", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        var output = process.StandardOutput.ReadToEndAsync();
        return await WaitForRestoreReceiptAsync(process.WaitForExitAsync(), output, () => process.ExitCode,
            () => { if (!process.HasExited) process.Kill(); }, TimeSpan.FromMinutes(4));
    }

    internal static async Task<ProtectionStep> WaitForRestoreReceiptAsync(Task exit, Task<string> output,
        Func<int> exitCode, Action terminateHelper, TimeSpan deadline)
    {
        try { await Task.WhenAll(exit, output).WaitAsync(deadline); }
        catch (TimeoutException)
        {
            // Only this query/checkpoint helper is ours. Windows may still be committing
            // the checkpoint. Keep the durable marker and reconcile by exact name.
            try { terminateHelper(); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            await exit;
            try { await output.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception ex) when (ex is IOException or TimeoutException) { }
            return new("Failed", "Unverified");
        }
        return ReadRestoreResult(exitCode(), await output);
    }

    internal static ProtectionStep ReadRestoreResult(int exit, string output)
    {
        var result = output.Trim();
        if (exit != 0) return new("Failed", "Unverified");
        return result.StartsWith("Created:", StringComparison.Ordinal) &&
            long.TryParse(result.AsSpan("Created:".Length), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var sequence) && sequence > 0
            ? new("Succeeded", RestoreSequence: sequence)
            : new("Failed", result is "Permission" or "ProtectionOff" or "RateLimit" or "Unverified" or "Pending" or "NotCreated" or "Unavailable" ? result : "Unverified");
    }

    internal static async Task<bool> ExportRegistryAsync(string path, string destination)
    {
        if (!UninstallBroker.IsRegistrationPath(path) || path.Contains('\0')) return false;
        var temporary = destination + ".tmp";
        if (File.Exists(temporary) || File.Exists(destination)) return false;
        try
        {
            using var process = Start("reg.exe", "export", path, temporary);
            var output = process.StandardOutput.ReadToEndAsync();
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
            catch (TimeoutException)
            {
                // This handle belongs only to the read-only registry export helper.
                if (!process.HasExited) process.Kill();
                await process.WaitForExitAsync();
                return false;
            }
            await output;
            if (process.ExitCode != 0 || !File.Exists(temporary) || (File.GetAttributes(temporary) & FileAttributes.ReparsePoint) != 0) return false;
            using (var file = new FileStream(temporary, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                if (!HasExpectedExportHeader(file, path)) return false;
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, destination);
            return true;
        }
        finally { File.Delete(temporary); }
    }

    internal static bool HasExpectedExportHeader(Stream file, string path)
    {
        var slash = path.IndexOf('\\');
        if (slash <= 0 || slash == path.Length - 1) return false;
        var root = path[..slash].ToUpperInvariant() switch
        {
            "HKCU" or "HKEY_CURRENT_USER" => "HKEY_CURRENT_USER",
            "HKLM" or "HKEY_LOCAL_MACHINE" => "HKEY_LOCAL_MACHINE",
            _ => null
        };
        if (root is null) return false;
        var header = $"Windows Registry Editor Version 5.00\r\n\r\n[{root}{path[slash..]}]\r\n";
        var prefix = new byte[Encoding.Unicode.GetByteCount(header) + 2];
        return file.ReadAtLeast(prefix, prefix.Length, throwOnEndOfStream: false) == prefix.Length && prefix[0] == 0xff && prefix[1] == 0xfe &&
            Encoding.Unicode.GetString(prefix.AsSpan(2)).Equals(header, StringComparison.OrdinalIgnoreCase);
    }

    private static Process Start(string file, params string[] args)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, file))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var argument in args) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new InvalidOperationException("The Windows protection helper did not start.");
    }
}
