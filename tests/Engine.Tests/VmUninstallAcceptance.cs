using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using WinUninstaller.Models;
using WinUninstaller.Services;

internal static class VmUninstallAcceptance
{
    private sealed class Progress<T>(Action<T> report) : IProgress<T>
    { public void Report(T value) => report(value); }

    internal static async Task<int> RunAsync(string kind, string identity, string scenario, string token, string report)
    {
        await RequireGuestAsync(token);
        if (scenario is not ("Success" or "Failure" or "Timeout" or "Cancel" or "Stop") || (kind != "EXE" && scenario != "Success"))
            throw new InvalidDataException("Unknown fixture scenario.");
        InstalledApp app;
        string? productCode = null;
        if (kind == "MSIX" && identity.StartsWith("U77.UninstallFixture_", StringComparison.Ordinal) && MsixDeploymentService.ValidIdentity(identity))
        {
            app = new() { Id = identity, Name = "U77 owned test package", Source = "MSIX", InstallerType = InstallType.Msix };
            if ((await MsixDeploymentService.QueryAsync(identity)).Verification != VerificationStatus.StillPresent)
                throw new InvalidDataException("The owned AppX package was not installed.");
        }
        else if (kind is "EXE" or "MSI" && UninstallBroker.IsRegistrationPath(identity))
        {
            app = RegistryDiscoveryService.ReadExactRegistration(identity) ?? throw new InvalidDataException("Fixture registration is absent.");
            var command = RegisteredUninstallCommand.PrepareLaunch(app, preferQuiet: true);
            if (kind == "MSI") productCode = RegisteredUninstallCommand.MsiProductOperand(command.Arguments);
            if (kind == "EXE" && (command.IsMsi || app.Name != "U77 Engine Wait Fixture" ||
                !identity.EndsWith(@"\U77EngineWaitFixture_is1", StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(Path.Combine(app.InstallLocation, "u77-owned-marker.txt"))) ||
                kind == "MSI" && (!command.IsMsi || !app.Name.StartsWith("7-Zip 26.06", StringComparison.Ordinal) || app.Publisher != "Igor Pavlov"))
                throw new InvalidDataException("The registration does not identify the expected installed fixture.");
        }
        else throw new InvalidDataException("The specified package is outside this acceptance suite.");

        var elapsed = Stopwatch.StartNew();
        var evidence = new List<string>();
        using var cancel = new CancellationTokenSource();
        var engine = new UninstallService(scenario == "Timeout" ? TimeSpan.FromSeconds(2) : TimeSpan.FromMinutes(2));
        var progress = new Progress<string>(message => evidence.Add($"{DateTimeOffset.UtcNow:O} {message}"));
        var stages = new Progress<UninstallOperationState>(value =>
        {
            evidence.Add($"{DateTimeOffset.UtcNow:O} {value}");
            if (scenario == "Cancel" && value == UninstallOperationState.AwaitingCompletion) cancel.CancelAfter(TimeSpan.FromMilliseconds(500));
        });
        var marker = kind == "EXE" ? Path.Combine(app.InstallLocation, "u77-owned-marker.txt") : null;
        UninstallService.UninstallResult? result = null;
        bool stopPassed = true;
        if (scenario == "Stop")
        {
            var stop = false;
            var calls = 0;
            var next = new InstalledApp { Id = "do-not-launch", Name = "Untouched queue item" };
            var queue = await BatchUninstallCoordinator.RunAsync([app, next], async current =>
            {
                if (++calls != 1 || !ReferenceEquals(current, app)) throw new InvalidOperationException("A second item was started.");
                result = await engine.UninstallAsync(app, true, progress, stages, cancel.Token);
                stop = true;
                return result;
            }, () => stop);
            stopPassed = calls == 1 && queue.Items.Count == 2 && queue.Items[1].State == BatchItemState.Skipped;
        }
        else result = await engine.UninstallAsync(app, true, progress, stages, cancel.Token);
        if (result is null) throw new InvalidOperationException("Missing uninstall result.");
        var observed = await QueueReviewVerifier.ObserveAsync(app);
        var nativeProductAbsent = kind != "MSI" || MsiInstallationContext.VerifyProductAbsent(productCode) == VerificationStatus.VerifiedRemoved;
        var pass = scenario switch
        {
            "Success" or "Stop" => result.Success && result.ObservedExitCode == 0 && result.Verification == VerificationStatus.VerifiedRemoved &&
                observed.State == "Absent" && nativeProductAbsent && (marker is null || !File.Exists(marker)) && stopPassed,
            "Failure" => !result.Success && observed.State == "Present" && result.ObservedExitCode.HasValue,
            "Timeout" => !result.Success && result.FailureCode == "UninstallTimeout" && elapsed.Elapsed < TimeSpan.FromSeconds(20) && observed.State == "Present",
            "Cancel" => !result.Success && result.FailureCode == "WaitCancelled" && observed.State == "Present",
            _ => false
        };
        File.WriteAllText(report, JsonSerializer.Serialize(new { pass, kind, scenario, elapsedMs = elapsed.ElapsedMilliseconds, result, observed,
            nativeProductAbsent, markerExists = marker is not null && File.Exists(marker), stopPassed, evidence }, new JsonSerializerOptions { WriteIndented = true }));
        return pass ? 0 : 1;
    }

    private static async Task RequireGuestAsync(string token)
    {
        if (!Guid.TryParseExact(token, "N", out _) || Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\BIOS",
            "SystemManufacturer", null) is not string manufacturer || !manufacturer.Contains("VMware", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("This acceptance runner requires a disposable VMware guest.");
        var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VMware", "VMware Tools", "vmtoolsd.exe"))
        { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
        info.ArgumentList.Add("--cmd"); info.ArgumentList.Add("info-get guestinfo.u77InstallerAcceptance");
        using var process = Process.Start(info) ?? throw new InvalidOperationException("VMware Tools is unavailable.");
        var read = process.StandardOutput.ReadToEndAsync();
        await Task.WhenAll(process.WaitForExitAsync(), read).WaitAsync(TimeSpan.FromSeconds(10));
        if (process.ExitCode != 0 || (await read).Trim() != token) throw new InvalidOperationException("Disposable guest token mismatch.");
    }
}
