using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace WinUninstaller.Services;

internal sealed class AppxAttemptLog(string operationId, string selectedPackage, string? directory = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly object Gate = new();
    private static string DirectoryPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WinUninstaller", "Logs", "AppX");
    private readonly string? _package = MsixDeploymentService.ValidIdentity(selectedPackage) ? selectedPackage : null;
    private readonly string? _path = LogPath(operationId, directory ?? DirectoryPath);
    internal const string Scope = "CurrentUser";

    private static string? LogPath(string id, string folder) => Guid.TryParseExact(id, "N", out var operation)
        ? Path.Combine(folder, $"AppX-{operation:N}.jsonl") : null;

    internal static string? ExistingPath(string id, string? directory = null)
    {
        var path = LogPath(id, directory ?? DirectoryPath);
        if (path is null) return null;
        try { return File.Exists(path) && IsLocalFile(path) ? path : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    private static bool IsLocalFile(string path)
    {
        const FileAttributes unsafeFile = FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Directory;
        if (File.Exists(path) && (File.GetAttributes(path) & unsafeFile) != 0) return false;
        for (var folder = new FileInfo(path).Directory; folder is not null; folder = folder.Parent)
            if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }

    internal void Requested(TimeSpan timeout) => Write("Requested", new
    {
        executable = "Windows PowerShell (system)", waitLimitMs = timeout.TotalMilliseconds,
        packageFamily = _package is null ? null : MsixDeploymentService.PackageFamily(_package)
    });

    internal void Launched(int pid) => Write("WorkerStarted", new { pid });

    internal async Task<string> ReadWorkerOutputAsync(StreamReader reader)
    {
        var receipt = "";
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (line.StartsWith("U77_RESULT:", StringComparison.Ordinal) && line.Length <= 4096)
                receipt = line;
            else
                RecordWorkerSignal(line);
        }
        return receipt;
    }

    internal void RecordWorkerSignal(string line)
    {
        if (_package is null || line.Length > 8192) return;
        const string before = "U77_BEFORE:";
        const string target = "U77_TARGET:";
        if (line == "U77_BEFORE_UNKNOWN") Write("Before", new { state = "Unknown" });
        else if (line.StartsWith(before, StringComparison.Ordinal))
        {
            var registrations = line[before.Length..].Split(',', StringSplitOptions.RemoveEmptyEntries);
            if (registrations.All(MatchesFamily))
                Write("Before", new { state = registrations.Length == 0 ? "Absent" : "Present", registrations });
        }
        else if (line.StartsWith(target, StringComparison.Ordinal) && MatchesFamily(line[target.Length..]))
        {
            var identity = line[target.Length..];
            Write("Command", new { command = $"Remove-AppxPackage -Package '{identity}' -Confirm:$false -ErrorAction Stop" });
        }
    }

    private bool MatchesFamily(string identity) => _package is not null && MsixDeploymentService.ValidIdentity(identity) &&
        MsixDeploymentService.PackageFamily(identity).Equals(MsixDeploymentService.PackageFamily(_package), StringComparison.OrdinalIgnoreCase);

    internal void WaitEnded(string reason, int pid, long elapsedMs) => Write("WaitEnded", new { reason, pid, elapsedMs });

    internal void WorkerExited(int pid, int exitCode, MsixDeploymentService.Receipt? receipt, bool hadStderr, bool receiptReadFailed) =>
        Write("WorkerExited", new
        {
            pid, exitCode, receipt = receipt?.State, hadStderr, receiptReadFailed,
            reason = receipt is not null && MsixDeploymentService.IsKnownDeploymentError(receipt.Error) ? receipt.Error : null,
            exceptionType = FormatHResult(receipt?.HResult) is null ? null : "PowerShellError",
            powershellHResult = FormatHResult(receipt?.HResult), deploymentHResult = FormatHResult(receipt?.DeploymentHResult)
        });

    internal void Observation(MsixDeploymentService.PackageState state, bool observationOnly) => Write("After", new
    {
        registration = state.Verification switch { VerificationStatus.VerifiedRemoved => "Absent", VerificationStatus.StillPresent => "Present", _ => "Unknown" },
        observationOnly, state.FailureCode, state.ElapsedMs, state.ExitCode, state.HResult, state.ExceptionType,
        registrations = state.Registered?.Where(MatchesFamily).ToArray()
    });

    internal void Result(UninstallService.UninstallResult result, bool retry = false) => Write(retry ? "RetryResult" : "Result", new
    {
        result.Success, verification = result.Verification.ToString(), result.FailureCode,
        observedExitCode = result.ExitObserved ? result.ExitCode : (int?)null
    });

    internal void Exception(string stage, Exception ex) => Write(stage, new
    { type = ExceptionKind(ex), hresult = FormatHResult(ex.HResult), nativeError = (ex as Win32Exception)?.NativeErrorCode });

    internal static string ExceptionKind(Exception ex) => ex switch
    {
        Win32Exception => "Win32Exception", UnauthorizedAccessException => "UnauthorizedAccessException",
        IOException => "IOException", TimeoutException => "TimeoutException", OperationCanceledException => "OperationCanceledException",
        JsonException => "JsonException", InvalidOperationException => "InvalidOperationException", _ => "Exception"
    };

    internal static string? FormatHResult(string? value)
    {
        if (value is null) return null;
        if (value.Length == 10 && value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            uint.TryParse(value.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hex)) return $"0x{hex:X8}";
        return int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var code) ? FormatHResult(code) : null;
    }

    internal static string FormatHResult(int value) => $"0x{unchecked((uint)value):X8}";

    private void Write(string stage, object details)
    {
        if (_path is null) return;
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                if (!IsLocalFile(_path)) return;
                var entry = JsonSerializer.Serialize(new { atUtc = DateTimeOffset.UtcNow, operationId, scope = Scope,
                    package = _package, stage, details }, Json);
                File.AppendAllText(_path, entry + Environment.NewLine);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { /* Diagnostic I/O is independent from deployment. */ }
    }
}
