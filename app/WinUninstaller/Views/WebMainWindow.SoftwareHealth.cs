using System.IO;
using System.Windows.Threading;
using Microsoft.Win32;
using WinUninstaller.Services;

namespace WinUninstaller.Views;

public partial class WebMainWindow
{
    private readonly List<SoftwareHealthScan.Result> _healthResults = [];
    private CancellationTokenSource? _healthCancel;
    private string? _healthFolder;
    private string _healthState = "Idle";

    private void RequireSoftwareHealthIdle()
    {
        if (CurrentWebPage != "software-health" || _healthCancel is not null)
            throw new InvalidOperationException("Software Health is busy or closed.");
        _apps.RequireMaintenanceIdle();
    }

    private Task ChooseSoftwareHealthFolderAsync()
    {
        RequireSoftwareHealthIdle();
        var picker = new OpenFolderDialog
        {
            Title = _main.LanguageCode == "ar" ? "اختر مجلد ملفات التثبيت" : "Choose a folder for installer files"
        };
        if (picker.ShowDialog(this) == true && !_closed)
        {
            _healthFolder = picker.FolderName;
            _ = ExecuteUiOperationAsync(ScanSoftwareHealthAsync);
        }
        return Task.CompletedTask;
    }

    private void OpenHealthManagement(string section)
    {
        RequireSoftwareHealthIdle();
        if (section is not ("webcam" or "microphone" or "location") && !_healthResults.Any(result => result.Key == section && result.Count > 0))
            throw new InvalidDataException("The Software Health finding is no longer available.");
        if (section == "packages" && _healthFolder is { } folder && Directory.Exists(folder) &&
            InstallationJournal.LocalPathWithoutLinks(folder))
        {
            var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
            { UseShellExecute = true };
            start.ArgumentList.Add(folder);
            LaunchControlTarget(start);
            return;
        }
        if (section is "webcam" or "microphone" or "location")
        {
            if (!_healthResults.Any(result => result.Key == "permissions" && result.Findings.Any(f => f.Reason == section)))
                throw new InvalidDataException("Permission finding is no longer available.");
            var uri = section switch { "webcam" => "ms-settings:privacy-webcam", "microphone" => "ms-settings:privacy-microphone", _ => "ms-settings:privacy-location" };
            LaunchControlTarget(new System.Diagnostics.ProcessStartInfo(uri) { UseShellExecute = true });
            return;
        }
        var settings = section switch
        {
            "outdated" or "stubborn" => ControlCenterService.WindowsAppsSettingsUri,
            "redundant" => "ms-settings:storagesense",
            "permissions" => "ms-settings:privacy",
            "notifications" => "ms-settings:notifications",
            "malicious" => "ms-settings:windowsdefender",
            _ => throw new InvalidDataException("Unsupported Software Health destination.")
        };
        LaunchControlTarget(new System.Diagnostics.ProcessStartInfo(settings) { UseShellExecute = true });
    }

    private async Task ScanSoftwareHealthAsync()
    {
        RequireSoftwareHealthIdle();
        using var cancel = new CancellationTokenSource();
        _healthCancel = cancel;
        _healthResults.Clear();
        _healthState = "Running";
        var inventory = new SoftwareHealthScan.Inventory(_apps.GetInventorySnapshot(), _apps.HasConfirmedInventory,
            _apps.InventoryState is "Loaded" or "Empty");
        var folder = _healthFolder;
        ScheduleState();
        try
        {
            await Task.Run(() => SoftwareHealthScan.Scan(inventory, _history.ReadHealthHistory, folder, result =>
            {
                Dispatcher.Invoke(() =>
                {
                    if (_closed) return;
                    _healthResults.Add(result);
                    ScheduleState();
                }, DispatcherPriority.Background, cancel.Token);
            }, cancel.Token), cancel.Token);
            _healthState = cancel.IsCancellationRequested ? "Cancelled" : "Done";
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { _healthState = "Cancelled"; }
        catch (Exception ex) { _healthState = "Failed"; WriteWebLog("Software Health scan failed: " + ex.GetType().Name); }
        finally { _healthCancel = null; if (!_closed) ScheduleState(); }
    }

    private object HealthPageDto() => new
    {
        state = _healthState, cancelRequested = _healthCancel?.IsCancellationRequested == true,
        folder = _healthFolder, results = _healthResults
    };
}
