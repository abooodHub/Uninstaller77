using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WinUninstaller.Models;

namespace WinUninstaller.Services;

/// <summary>AppX cmdlets are synchronous deployment operations. Require a matching
/// terminal receipt and a separate package-state query; process exit alone is insufficient.</summary>
public sealed class MsixDeploymentService
{
    public sealed record PackageState(VerificationStatus Verification, string Error, string FailureCode, long ElapsedMs)
    {
        internal string[]? Registered { get; init; }
        internal int? ExitCode { get; init; }
        internal string? HResult { get; init; }
        internal string? ExceptionType { get; init; }
    }
    public sealed record Receipt(string OperationId, string Package, string State, string Error, string HResult, string DeploymentHResult = "");
    private sealed record Pending(InstalledApp App, string OperationId, AppxAttemptLog Log, Process Process, Task<string> Output, Task<string> Errors);
    private volatile Pending? _pending;
    public bool HasPendingOperation => _pending is not null;
    internal static bool CanReleaseReview(string expectedId, string pendingId, bool processExited, bool outputCompleted, bool errorsCompleted) =>
        string.Equals(expectedId, pendingId, StringComparison.Ordinal) && processExited && outputCompleted && errorsCompleted;

    // Explicit acknowledgment retires a finished deployment worker's uncertain
    // receipt without declaring removal successful or touching a package.
    internal bool TryReleaseCompletedReview(InstalledApp app)
    {
        if (_pending is null) return true;
        try
        {
            if (!CanReleaseReview(app.Id, _pending.App.Id, _pending.Process.HasExited,
                _pending.Output.IsCompleted, _pending.Errors.IsCompleted)) return false;
            _pending.Process.Dispose(); _pending = null;
            return true;
        }
        catch { return false; }
    }
    public static bool ValidIdentity(string identity) => identity is { Length: > 0 and <= 255 } &&
        Regex.IsMatch(identity, @"\A[A-Za-z0-9.-]+_\d+\.\d+\.\d+\.\d+_[A-Za-z0-9]+_[A-Za-z0-9.~+-]*_[A-Za-z0-9]{13}\z");

    internal static string IdentityName(string identity)
    {
        var separator = identity.IndexOf('_');
        return separator > 0 ? identity[..separator] : identity;
    }

    internal static string PackageFamily(string identity) => IdentityName(identity) + identity[identity.LastIndexOf('_')..];

    public static Receipt? ParseReceipt(string output, string operationId, string package)
    {
        var line = output.Split('\n').LastOrDefault(row => row.StartsWith("U77_RESULT:", StringComparison.Ordinal));
        if (line is null) return null;
        try
        {
            using var document = JsonDocument.Parse(line[11..]);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String || !fields.TryAdd(property.Name, property.Value.GetString()!))
                    return null;
            }
            string Read(string name) => fields.GetValueOrDefault(name, "");
            if (Read("operationId") != operationId || Read("package") != package) return null;
            var state = Read("state");
            return state is "Removed" or "Failed" or "Protected" or "Absent" or "Present"
                ? new(operationId, package, state, Read("error"), Read("hresult"), Read("deploymentHResult")) : null;
        }
        catch (JsonException) { return null; }
    }

    public static UninstallService.UninstallResult Evaluate(int exitCode, Receipt? receipt, PackageState query, string stderr)
        => EvaluateCore(exitCode, receipt, query, stderr) with { ExitObserved = true };

    private static UninstallService.UninstallResult EvaluateCore(int exitCode, Receipt? receipt, PackageState query, string stderr)
    {
        var details = string.Join("\n", new[] { receipt?.Error, AppxAttemptLog.FormatHResult(receipt?.HResult),
            AppxAttemptLog.FormatHResult(receipt?.DeploymentHResult), stderr, query.Error }.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct());
        if (query.Verification == VerificationStatus.Unknown)
            return new(false, exitCode, VerificationStatus.Unknown, "MSIX verification query failed.", details, query.FailureCode);
        if (exitCode == 2 && receipt?.State == "Absent" && query.Verification == VerificationStatus.VerifiedRemoved)
            return new(false, exitCode, query.Verification, "The package was already absent; no removal was performed.", details, "RegistrationAbsent");
        if (exitCode == 0 && receipt?.State == "Removed" && query.Verification == VerificationStatus.VerifiedRemoved)
            return new(true, exitCode, VerificationStatus.VerifiedRemoved, "MSIX package removal was verified.", "");
        if ((receipt?.State == "Removed" && (exitCode != 0 || query.Verification != VerificationStatus.VerifiedRemoved)) ||
            (receipt?.State == "Absent" && query.Verification != VerificationStatus.VerifiedRemoved) ||
            (receipt?.State is "Present" or "Protected" && query.Verification != VerificationStatus.StillPresent))
            return new(false, exitCode, VerificationStatus.Unknown, "MSIX deployment and verification did not agree.", details, "MsixVerificationMismatch");
        if (receipt is null)
            return new(false, exitCode, VerificationStatus.Unknown, "MSIX completion receipt was missing or invalid.", details, "MissingMsixReceipt");
        var message = receipt.State == "Protected" ? "This Windows package does not support removal."
            : receipt.State == "Absent" ? "The package was already absent; no removal was performed."
            : "MSIX package removal failed.";
        return new(false, exitCode, query.Verification, message, details,
            receipt.State == "Protected" ? "ProtectedPackage" : "MsixDeploymentFailed");
    }

    internal async Task<UninstallService.UninstallResult> RemoveAsync(string operation, InstalledApp app, TimeSpan timeout, AppxAttemptLog log,
        IProgress<string>? progress, IProgress<UninstallOperationState>? state, CancellationToken cancellation)
    {
        if (operation is not { Length: 32 } || !Guid.TryParseExact(operation, "N", out _)) return new(false, -1, VerificationStatus.Unknown, "Invalid operation identity.", "", "InvalidOperationId");
        if (!ValidIdentity(app.Id)) return new(false, -1, VerificationStatus.StillPresent, "Invalid MSIX identity.", "Package identity is invalid.", "InvalidMsixIdentity");
        if (_pending is not null) return new(false, -3, VerificationStatus.Unknown, "Previous MSIX removal requires review.", "", "NeedsUserAttention");
        var script = $$"""
            $ErrorActionPreference='Stop'
            $ProgressPreference='SilentlyContinue'
            function Complete-U77($state,$errorText,$errorCode,$exitCode,$deploymentCode='') {
              $result=@{operationId='{{operation}}';package='{{app.Id}}';state=$state;error=$errorText;hresult=$errorCode;deploymentHResult=$deploymentCode}
              [Console]::Out.WriteLine('U77_RESULT:' + ($result | ConvertTo-Json -Compress))
              exit $exitCode
            }
            $observed=$false
            try {
              $family=@(Get-AppxPackage -Name '{{IdentityName(app.Id)}}' -PackageTypeFilter Main,Bundle -ErrorAction Stop | Where-Object PackageFamilyName -EQ '{{PackageFamily(app.Id)}}')
              [Console]::Out.WriteLine('U77_BEFORE:' + (($family | ForEach-Object PackageFullName) -join ','))
              $observed=$true
              $installed=@($family | Where-Object PackageFullName -EQ '{{app.Id}}')
              if ($installed.Count -eq 0 -and $family.Count -ne 0) { Complete-U77 'Failed' 'The selected version changed. Refresh the application list and confirm the new registration.' '' 1 }
              if ($installed.Count -eq 0) { Complete-U77 'Absent' '' '' 2 }
              if ($installed.Count -ne 1) { Complete-U77 'Failed' 'The selected package did not resolve to one registration.' '' 1 }
              if ($installed[0].NonRemovable -or $installed[0].IsFramework) { Complete-U77 'Protected' 'Windows marks this package as protected or a framework.' '' 5 }
              $target=$installed[0]
              if (!$target.IsBundle) {
                $bundles=@($family | Where-Object { $_.IsBundle -and $_.Version -eq $target.Version })
                if ($bundles.Count -gt 1) { Complete-U77 'Failed' 'More than one matching bundle was registered.' '' 1 }
                if ($bundles.Count -eq 1) { $target=$bundles[0] }
              }
              if ($target.NonRemovable) { Complete-U77 'Protected' 'Windows marks the selected bundle as protected.' '' 5 }
              [Console]::Out.WriteLine('U77_TARGET:' + $target.PackageFullName)
              Remove-AppxPackage -Package $target.PackageFullName -Confirm:$false -ErrorAction Stop
              Complete-U77 'Removed' '' '' 0
            } catch {
              if (!$observed) { [Console]::Out.WriteLine('U77_BEFORE_UNKNOWN') }
              $deploymentCode=[regex]::Match($_.Exception.Message,'(?i)\b0x8[0-9a-f]{7}\b').Value
              Complete-U77 'Failed' 'Windows PowerShell reported an AppX error.' ([string]$_.Exception.HResult) 1 ([string]$deploymentCode)
            }
            """;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            var clock = Stopwatch.StartNew();
            var process = Process.Start(Command(script)) ?? throw new InvalidOperationException("PowerShell did not start.");
            log.Launched(process.Id);
            // Once Windows deployment starts, cancellation becomes an observation request only.
            // Do not cut IPC reads or kill the external deployment process mid-transaction.
            _pending = new(app, operation, log, process,
                log.ReadWorkerOutputAsync(process.StandardOutput),
                process.StandardError.ReadToEndAsync(CancellationToken.None));
            state?.Report(UninstallOperationState.AwaitingCompletion);
            progress?.Report($"Removing MSIX Package '{app.Name}'...");
            try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(timeout, cancellation); }
            catch (TimeoutException)
            {
                log.WaitEnded("MsixDeploymentTimeout", process.Id, clock.ElapsedMilliseconds);
                var observation = await QueryAsync(app.Id, TimeSpan.FromSeconds(5), CancellationToken.None);
                log.Observation(observation, observationOnly: true);
                return new(false, -3, VerificationStatus.Unknown, "MSIX removal is still awaiting completion.",
                    $"PID: {process.Id}. The Windows deployment was not terminated.", "MsixDeploymentTimeout") { AppxObservation = observation };
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                log.WaitEnded("WaitCancelled", process.Id, clock.ElapsedMilliseconds);
                return new(false, -3, VerificationStatus.Unknown, "Waiting was cancelled. The uninstaller was not terminated.",
                    $"AppX deployment helper PID: {process.Id}.", "WaitCancelled");
            }
            state?.Report(UninstallOperationState.Verifying);
            progress?.Report("Verifying uninstallation status for the current user's package...");
            return await CompletePendingAsync();
        }
        catch (OperationCanceledException) { return new(false, -2, VerificationStatus.StillPresent, "Cancelled before launch.", "No uninstaller was started.", "Cancelled"); }
        catch (Exception ex)
        {
            log.Exception("WorkerException", ex);
            return new(false, -1, _pending is null ? VerificationStatus.StillPresent : VerificationStatus.Unknown,
                _pending is null ? "MSIX process could not be launched." : "MSIX removal exception.", AppxAttemptLog.FormatHResult(ex.HResult),
                _pending is null ? "MsixLaunchFailed" : "MsixDeploymentException");
        }
    }

    internal async Task<UninstallService.UninstallResult> RetryAsync(InstalledApp app)
    {
        if (_pending?.App.Id != app.Id)
            return new(false, -3, VerificationStatus.Unknown, "No reliable live process evidence is available.", "Review the interrupted operation manually.", "NeedsUserAttention");
        var pending = _pending;
        var result = !pending.Process.HasExited
            ? new UninstallService.UninstallResult(false, -3, VerificationStatus.Unknown, "MSIX removal is still awaiting completion.", $"PID: {pending.Process.Id}", "MsixDeploymentTimeout")
            : await CompletePendingAsync();
        pending.Log.Result(result, retry: true);
        return result;
    }

    private async Task<UninstallService.UninstallResult> CompletePendingAsync()
    {
        var pending = _pending!;
        var receiptReadFailed = false;
        try { await Task.WhenAll(pending.Output, pending.Errors).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception ex) when (ex is TimeoutException or IOException or InvalidOperationException)
        { receiptReadFailed = true; pending.Log.Exception("ReceiptReadException", ex); }
        var output = pending.Output.IsCompletedSuccessfully ? pending.Output.Result : "";
        var hadStderr = pending.Errors.IsCompletedSuccessfully && pending.Errors.Result.Length != 0;
        var receipt = ParseReceipt(output, pending.OperationId, pending.App.Id);
        if (receipt is not null && !IsKnownDeploymentError(receipt.Error)) receipt = receipt with { Error = "" };
        var exitCode = pending.Process.ExitCode;
        pending.Log.WorkerExited(pending.Process.Id, exitCode, receipt, hadStderr, receiptReadFailed);
        var query = await QueryAsync(pending.App.Id);
        pending.Log.Observation(query, observationOnly: false);
        var result = Evaluate(exitCode, receipt, query, receiptReadFailed ? "The deployment receipt could not be read completely." : "") with { AppxObservation = query };
        if (result.Verification != VerificationStatus.Unknown || receiptReadFailed)
        { pending.Process.Dispose(); _pending = null; }
        return result;
    }

    internal static bool IsKnownDeploymentError(string value) => value is
        "The selected version changed. Refresh the application list and confirm the new registration." or
        "The selected package did not resolve to one registration." or
        "Windows marks this package as protected or a framework." or
        "More than one matching bundle was registered." or
        "Windows marks the selected bundle as protected." or
        "Windows PowerShell reported an AppX error.";

    public static async Task<PackageState> QueryAsync(string package, TimeSpan? timeout = null, CancellationToken cancellation = default)
    {
        if (!ValidIdentity(package)) return new(VerificationStatus.Unknown, "Invalid package identity.", "InvalidMsixIdentity", 0);
        var clock = Stopwatch.StartNew();
        try
        {
            var script = $$"""
                $ErrorActionPreference='Stop'
                try {
                  $items=@(Get-AppxPackage -Name '{{IdentityName(package)}}' -PackageTypeFilter Main,Bundle -ErrorAction Stop | Where-Object PackageFamilyName -EQ '{{PackageFamily(package)}}')
                  @{package='{{package}}';registered=@($items | ForEach-Object PackageFullName)} | ConvertTo-Json -Compress
                  exit 0
                } catch { [Console]::Error.WriteLine('U77_HRESULT:' + $_.Exception.HResult); exit 1 }
                """;
            using var process = Process.Start(Command(script));
            if (process is null) return new(VerificationStatus.Unknown, "Package query did not start.", "MsixQueryLaunchFailed", clock.ElapsedMilliseconds);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(20));
            var outputTask = process.StandardOutput.ReadToEndAsync(deadline.Token); var errorTask = process.StandardError.ReadToEndAsync(deadline.Token);
            try { await Task.WhenAll(process.WaitForExitAsync(deadline.Token), outputTask, errorTask).WaitAsync(deadline.Token); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                // This helper only queries packages. It is never the deployment worker.
                if (!process.HasExited) { try { process.Kill(); } catch (InvalidOperationException) when (process.HasExited) { } }
                await process.WaitForExitAsync(CancellationToken.None);
                cancellation.ThrowIfCancellationRequested();
                return new(VerificationStatus.Unknown, "The read-only package query timed out.", "MsixQueryTimeout", clock.ElapsedMilliseconds);
            }
            var output = await outputTask; var errors = await errorTask;
            if (process.ExitCode != 0)
            {
                const string prefix = "U77_HRESULT:";
                var errorLine = errors.Split('\n').LastOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal));
                var hresult = AppxAttemptLog.FormatHResult(errorLine?[prefix.Length..].Trim());
                return new(VerificationStatus.Unknown, "Windows PowerShell could not query the package. " + hresult, "MsixQueryFailed", clock.ElapsedMilliseconds)
                { ExitCode = process.ExitCode, HResult = hresult, ExceptionType = "PowerShellError" };
            }
            using var document = JsonDocument.Parse(output);
            if (document.RootElement.GetProperty("package").GetString() != package)
                return new(VerificationStatus.Unknown, "Package query identity mismatch.", "MsixQueryIdentityMismatch", clock.ElapsedMilliseconds);
            var registered = document.RootElement.GetProperty("registered").EnumerateArray().Select(row => row.GetString()!).ToArray();
            if (registered.Any(identity => !ValidIdentity(identity) || !PackageFamily(identity).Equals(PackageFamily(package), StringComparison.OrdinalIgnoreCase)))
                return new(VerificationStatus.Unknown, "Package family query returned an invalid identity.", "MsixQueryIdentityMismatch", clock.ElapsedMilliseconds);
            return new(registered.Length == 0 ? VerificationStatus.VerifiedRemoved : VerificationStatus.StillPresent,
                registered.Length == 0 ? "" : "Registered for the current user: " + string.Join(", ", registered), "None", clock.ElapsedMilliseconds)
            { Registered = registered, ExitCode = process.ExitCode };
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            var hresult = AppxAttemptLog.FormatHResult(ex.HResult);
            return new(VerificationStatus.Unknown, "Package query exception. " + hresult, "MsixQueryException", clock.ElapsedMilliseconds)
            { HResult = hresult, ExceptionType = AppxAttemptLog.ExceptionKind(ex) };
        }
    }

    private static ProcessStartInfo Command(string script)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        start.ArgumentList.Add("-NoProfile"); start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-EncodedCommand");
        start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes("[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false);\n" + script)));
        return start;
    }
}
