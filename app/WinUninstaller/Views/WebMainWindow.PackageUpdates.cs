using System.ComponentModel;
using System.IO;
using WinUninstaller.Services;

namespace WinUninstaller.Views;

public partial class WebMainWindow
{
    private CancellationTokenSource? _packageCheckCancel;
    private string _packageCheckState = "Idle";
    private string _packageCheckReport = "";
    private PackageUpdateCheck.Package[] _packageRows = [];

    private async Task CheckPackageUpdatesAsync()
    {
        if (CurrentWebPage != "control" || _packageCheckCancel is not null || _packageUpgradeRunning)
            throw new InvalidOperationException("Update check is unavailable.");
        using var cancel = new CancellationTokenSource();
        _packageCheckCancel = cancel;
        _packageCheckState = "Running";
        _packageUpgradeResult = "";
        _packageCheckReport = "";
        _packageRows = [];
        ScheduleState();
        try
        {
            _packageCheckReport = await PackageUpdateCheck.CheckAsync(cancel.Token);
            _packageRows = PackageUpdateCheck.ParsePackages(_packageCheckReport);
            _packageCheckState = "Completed";
        }
        catch (OperationCanceledException)
        {
            _packageCheckState = cancel.IsCancellationRequested ? "Cancelled" : "TimedOut";
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            _packageCheckState = "Failed";
            _packageCheckReport = ex.Message.Length > 4096 ? ex.Message[..4096] : ex.Message;
        }
        finally
        {
            _packageCheckCancel = null;
            if (!_closed) ScheduleState();
        }
    }

    private bool _packageUpgradeRunning;
    private string _packageUpgradeResult = "";

    private async Task UpgradePackageAsync(string id)
    {
        if (_packageUpgradeRunning || _packageCheckState != "Completed" || !PackageUpdateCheck.IsListedPackage(id, _packageCheckReport)) return;
        var arabic = _main.LanguageCode == "ar";
        var message = arabic ? $"تشغيل تحديث {id} عبر WinGet؟ قد تظهر مطالبات من المثبّت." :
            $"Run the WinGet upgrade for {id}? The installer may display prompts.";
        if (System.Windows.MessageBox.Show(this, message, "WinGet", System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Question, System.Windows.MessageBoxResult.No) != System.Windows.MessageBoxResult.Yes) return;
        _packageUpgradeRunning = true;
        _packageUpgradeResult = "";
        ScheduleState();
        try
        {
            using var process = PackageUpdateCheck.StartInteractiveUpgrade(id);
            await process.WaitForExitAsync();
            _packageUpgradeResult = $"WinGet exit code: 0x{unchecked((uint)process.ExitCode):X8}.";
            _packageCheckState = "Stale";
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException)
        { _packageUpgradeResult = ex.Message; _packageCheckState = "Stale"; }
        finally { _packageUpgradeRunning = false; if (!_closed) ScheduleState(); }
    }

    private object PackageCheckDto() => new { state = _packageCheckState, report = _packageCheckReport,
        upgradeRunning = _packageUpgradeRunning, upgradeResult = _packageUpgradeResult,
        packages = _packageCheckState == "Completed" ? _packageRows : [] };
}
