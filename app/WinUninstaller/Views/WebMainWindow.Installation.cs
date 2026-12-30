using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using Microsoft.Win32;
using WinUninstaller.Services;

namespace WinUninstaller.Views;

public partial class WebMainWindow
{
    private static readonly JsonSerializerOptions InstallationExportJson = new() { WriteIndented = true };
    private CancellationTokenSource? _installationFinish;
    private CancellationTokenSource? _installationCancel;
    private InstallationReport? _activeInstallation;
    private InstallationReport[] _installationLogs = [];
    private Task? _installationLogsLoad;

    private Task LoadInstallationLogsAsync() => _installationLogsLoad ??= ReadInstallationLogsAsync();

    private async Task ReadInstallationLogsAsync()
    {
        string? readError = null;
        try
        {
            var reports = await Task.Run(() => _apps.InstallationLogs.Recent(error => readError = error, maximumFiles: 11));
            if (!_closed) _installationLogs = reports;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { readError = ex.Message; _installationLogsLoad = null; }
        if (!_closed && readError is not null) _apps.SetWebNotice(readError, true);
        if (!_closed) ScheduleState();
    }

    private Task ChooseInstallationScopeAsync(string registryScope, bool launchInstaller)
    {
        var picker = new OpenFolderDialog { Title = UiStrings.Get(_main.LanguageCode, "monitorChooseDirectory") };
        if (picker.ShowDialog(this) != true || _closed) return Task.CompletedTask;
        ProcessStartInfo? installer = null;
        string? selected = null;
        if (launchInstaller)
        {
            var filePicker = new OpenFileDialog
            {
                Title = UiStrings.Get(_main.LanguageCode, "monitorChooseInstaller"),
                Filter = "Windows installers (*.exe;*.msi)|*.exe;*.msi",
                CheckFileExists = true,
                Multiselect = false
            };
            if (filePicker.ShowDialog(this) != true || _closed) return Task.CompletedTask;
            selected = filePicker.FileName;
            var extension = Path.GetExtension(selected).ToUpperInvariant();
            if (extension is not (".EXE" or ".MSI") || !InstallationJournal.LocalPathWithoutLinks(selected) ||
                new DriveInfo(Path.GetPathRoot(selected)!).DriveType != DriveType.Fixed)
                throw new InvalidDataException(UiStrings.Get(_main.LanguageCode, "monitorInvalidInstaller"));
            // The Windows Installer service can act outside the MSI client's process tree.
            installer = extension == ".MSI"
                ? new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"), "/i \"" + selected + "\"")
                : new ProcessStartInfo(selected);
            installer.WorkingDirectory = Path.GetDirectoryName(selected)!;
        }
        _ = ExecuteUiOperationAsync(() => RecordInstallationAsync(picker.FolderName, registryScope, installer, selected));
        return Task.CompletedTask;
    }

    private async Task RecordInstallationAsync(string root, string registryScope, ProcessStartInfo? installer, string? selectedInstaller)
    {
        _apps.RequireMaintenanceIdle();
        using var finish = new CancellationTokenSource();
        using var cancel = new CancellationTokenSource();
        _installationFinish = finish;
        _installationCancel = cancel;
        _activeInstallation = null;
        _apps.IsInstallationRecording = true;
        ScheduleState();
        try
        {
            var recorder = new InstallationRecorder(_apps.InstallationLogs);
            await Task.Run(() => recorder.RecordAsync(root, registryScope, report =>
                Dispatcher.Invoke(() => { _activeInstallation = report; ScheduleState(); }, DispatcherPriority.Background),
                installer, selectedInstaller, installer is null, finish.Token, cancel.Token));
        }
        finally
        {
            _installationFinish = null;
            _installationCancel = null;
            _apps.IsInstallationRecording = false;
            if (_installationLogsLoad is { } previousLoad) await previousLoad;
            _installationLogsLoad = null;
            if (!_closed) await LoadInstallationLogsAsync();
            if (!_closed && _activeInstallation is { State: "Completed", Registration: not null })
                await _apps.LoadAppsAsync();
        }
    }

    private async Task ExportInstallationReportAsync(InstallationReport report)
    {
        var picker = new SaveFileDialog
        {
            Title = UiStrings.Get(_main.LanguageCode, "monitorExportTitle"),
            Filter = "JSON (*.json)|*.json",
            FileName = "Uninstaller77-Installation-" + report.Id + ".json",
            AddExtension = true,
            OverwritePrompt = true
        };
        if (picker.ShowDialog(this) == true)
        {
            using var destination = new FileStream(picker.FileName, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true);
            await JsonSerializer.SerializeAsync(destination, report, InstallationExportJson);
            _apps.SetWebNotice(UiStrings.Get(_main.LanguageCode, "monitorExported"));
        }
    }

    private object InstallationPageDto() => new
    {
        loading = _installationLogsLoad is { IsCompleted: false },
        busy = _installationFinish is not null,
        finishing = _installationFinish?.IsCancellationRequested == true,
        cancelling = _installationCancel?.IsCancellationRequested == true,
        active = _activeInstallation is null ? null : InstallationReportDto(_activeInstallation),
        reports = _installationLogs.Where(report => report.Id != _activeInstallation?.Id).Take(10).Select(InstallationReportDto).ToArray()
    };

    private object InstallationReportDto(InstallationReport report) => new
    {
        report.Id, report.Root, report.RegistryScope, report.State, report.StartedAt, report.FinishedAt,
        report.BaselineFiles, report.BaselineKeys, program = report.Registration?.Name,
        report.Installer, report.CaptureMode, report.Outcome, processCount = report.Processes?.Length ?? 0,
        processes = report.Processes?.Take(20).ToArray(),
        count = report.Changes.Length, linkedCount = report.Changes.Count(change => change.Association == "RegistrationLinked"), issues = report.Issues,
        changes = report.Changes.OrderByDescending(change => change.At).Take(80).Select(change => new
        { change.Kind, change.Change, change.Path, change.At, change.Phase, change.Association, change.View, change.Confidence, change.Evidence, change.ProcessId, change.ValueName,
            artifactLabel = change.Artifact is "Service" or "ScheduledTask" or "ComRegistration" or "Startup" or "LibraryFile"
                ? UiStrings.Get(_main.LanguageCode, "monitorArtifact" + change.Artifact) : null }).ToArray()
    };
}
