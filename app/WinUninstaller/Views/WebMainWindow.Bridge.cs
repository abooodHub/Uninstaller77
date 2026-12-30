using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using WinUninstaller.Models;
using WinUninstaller.Services;

namespace WinUninstaller.Views;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "The WebView control is owned by WPF and is explicitly disposed in WebMainWindow.OnClosed.")]
public partial class WebMainWindow
{
    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            // CoreWebView2 callbacks are normally raised on the WPF dispatcher, but
            // process recovery and async navigation can deliver a callback without
            // the owning dispatcher context. Every payload handler reads WPF-bound
            // collections and posts back through CoreWebView2, so normalize the
            // callback onto the window's dispatcher before touching either object.
            if (!Dispatcher.CheckAccess())
            {
                await Dispatcher.InvokeAsync(() => HandleWebMessageReceivedAsync(sender, e)).Task.Unwrap();
                return;
            }

            await HandleWebMessageReceivedAsync(sender, e);
        }
        catch (Exception ex)
        {
            // Event handlers are async void by framework contract. Dispatcher
            // shutdown or browser teardown must be diagnosed instead of escaping
            // through WPF as an unhandled process-level exception.
            WriteWebLog("Web message callback terminated during browser teardown: " + ex);
        }
    }

    private async Task HandleWebMessageReceivedAsync(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_closed || !ReferenceEquals(sender, Browser.CoreWebView2)) return;
        if (!WebUiProtocol.IsTrustedSource(e.Source)) return;
        string id = "";
        string operation = "<unparsed>";
        try
        {
            string json;
            try { json = e.WebMessageAsJson; }
            catch (Exception ex)
            {
                PostUiMessage(new { type = "error", id = "", error = "Malformed envelope: " + ex.Message });
                return;
            }

            if (!WebUiProtocol.TryParse(json, out var request, out var error))
            {
                PostUiMessage(new { type = "error", id = "", error });
                return;
            }

            id = request!.Id;
            operation = request.Operation;
            WriteWebLog("UI request received: op=" + operation);
            await DispatchAsync(request);
            if (!_closed)
            {
                if (operation is "inventoryRendered" or "performanceMark")
                    PostUiMessage(new { type = "response", id = request.Id, ok = true });
                else
                    PostUiMessage(new { type = "response", id = request.Id, ok = true, state = BuildState() });
            }
            if (!_closed && !_uiReady && operation == "getState")
            {
                _uiReady = true;
                _uiReadyTimer.Stop();
                StartupErrorPanel.Visibility = Visibility.Collapsed;
                BrowserContainer.Visibility = Visibility.Visible;
                WriteWebLog("React desktop bridge ready.");
#if DEBUG
                _ = RunVisualQaAsync();
#endif
            }
        }
        catch (Exception ex)
        {
            WriteWebLog($"Message handler error; operation={operation}; id={id}: {ex}");
            var error = UiStrings.IsDispatcherAccessError(ex)
                ? UiStrings.Get(_apps.LanguageCode, "uiThreadAccessError")
                : ex.Message;
            PostUiMessage(new { type = "response", id, ok = false, error });
        }
    }

    private async Task DispatchAsync(WebUiRequest request)
    {
        var p = request.Payload;
        if (!WebUiProtocol.CanDispatch(request.Operation, _apps.IsUnregisteredBusy, _apps.IsCleaningResiduals, _dialogPending))
            throw new InvalidOperationException("UnregisteredApp:OperationBusy");
        switch (request.Operation)
        {
            case "closeUnregistered": RequireOnly(p); _apps.CloseUnregisteredReview(); break;
            case "confirmUnregistered":
                var planId = UnregisteredAppService.ReadAction(p, confirmation: true);
                _ = ExecuteUiOperationAsync(() => _apps.ConfirmUnregisteredAsync(planId, true));
                break;
            case "retryUnregisteredDelete":
                var retryPlan = UnregisteredAppService.ReadAction(p, confirmation: true);
                _ = ExecuteUiOperationAsync(() => _apps.RetryUnregisteredDeletionAsync(retryPlan));
                break;
            case "getState": RequireOnly(p); break;
            case "performanceMark":
                RequireOnly(p, "action");
                var performanceAction = ReadString(p, "action", 24);
                if (performanceAction is not ("Idle" or "Scroll" or "Hover" or "Sort" or "Search")) throw new InvalidDataException("Unknown performance action.");
                if (_measurePerformance) _performanceAction = performanceAction;
                break;
            case "navigate":
                RequireOnly(p, "target");
                var target = ReadString(p, "target", 32);
                if (target is "BrowserExtensions" or "StartupApps" or "InstallMonitor" or "SoftwareHealth" or "ControlCenter")
                {
                    _workspacePage = target;
                }
                else
                {
                    _workspacePage = null;
                    _main.NavigateTo(target);
                }

                if (target == "BrowserExtensions" && !_extensionsScanned) _ = ExecuteUiOperationAsync(ScanExtensionsAsync);
                if (target == "StartupApps" && _startupInventory is null) _ = ScanStartupAppsAsync();
                if (target == "InstallMonitor") _ = LoadInstallationLogsAsync();
                if (target == "ControlCenter") _history.LoadHistory();
                break;
            case "scanSoftwareHealth":
                RequireOnly(p);
                RequireSoftwareHealthIdle();
                _ = ExecuteUiOperationAsync(ScanSoftwareHealthAsync);
                break;
            case "chooseSoftwareHealthFolder":
                RequireOnly(p);
                RequireSoftwareHealthIdle();
                QueueDesktopDialog(ChooseSoftwareHealthFolderAsync);
                break;
            case "cancelSoftwareHealth":
                RequireOnly(p);
                if (CurrentWebPage != "software-health" || _healthCancel is null)
                    throw new InvalidDataException("No active Software Health scan.");
                _healthCancel.Cancel();
                break;
            case "reviewBrokenRegistration":
                RequireOnly(p, "appId");
                RequireSoftwareHealthIdle();
                var brokenAppId = ReadString(p, "appId", 512);
                if (!_healthResults.Any(result => result.Key == "stubborn" && result.Findings.Any(finding => finding.AppId == brokenAppId)))
                    throw new InvalidDataException(UiStrings.Get(_main.LanguageCode, "residualSelectionChanged"));
                await _apps.ReviewBrokenRegistrationAsync(brokenAppId);
                break;
            case "startInstallationRecording":
                RequireOnly(p, p.TryGetProperty("launchInstaller", out _) ? ["registryScope", "launchInstaller"] : ["registryScope"]);
                if (CurrentWebPage != "install-monitor" || _installationFinish is not null) throw new InvalidOperationException("An installation recording is already active or the monitor is closed.");
                _apps.RequireMaintenanceIdle();
                var registryScope = ReadString(p, "registryScope", 192).Trim();
                if (registryScope.Length > 0 && !InstallationScope.Valid(registryScope))
                    throw new InvalidDataException(UiStrings.Get(_main.LanguageCode, "monitorInvalidScope"));
                var launchInstaller = p.TryGetProperty("launchInstaller", out _) && ReadBool(p, "launchInstaller");
                QueueDesktopDialog(() => ChooseInstallationScopeAsync(registryScope, launchInstaller));
                break;
            case "finishInstallationRecording":
                RequireOnly(p, "id");
                if (CurrentWebPage != "install-monitor" || _installationFinish is null || _installationCancel?.IsCancellationRequested == true ||
                    _activeInstallation is not { State: "Monitoring" } active || active.Id != ReadString(p, "id", 32))
                    throw new InvalidOperationException("The current installation recording is not ready to finish.");
                _installationFinish.Cancel();
                ScheduleState();
                break;
            case "cancelInstallationRecording":
                RequireOnly(p);
                if (CurrentWebPage != "install-monitor" || _installationFinish is null || _installationFinish.IsCancellationRequested || _installationCancel is null)
                    throw new InvalidOperationException(UiStrings.Get(_main.LanguageCode, "monitorNoActiveRecording"));
                _installationCancel.Cancel();
                break;
            case "exportInstallationRecording":
                RequireOnly(p, "id");
                var reportId = ReadString(p, "id", 32);
                var installationReport = _activeInstallation?.Id == reportId ? _activeInstallation : _installationLogs.FirstOrDefault(record => record.Id == reportId);
                if (CurrentWebPage != "install-monitor" || _installationFinish is not null || installationReport is null || installationReport.State is "Capturing" or "Monitoring")
                    throw new InvalidOperationException(UiStrings.Get(_main.LanguageCode, "monitorReportUnavailable"));
                QueueDesktopDialog(() => ExportInstallationReportAsync(installationReport));
                break;
            case "upgradePackage":
                RequireOnly(p, "id");
                var packageId = ReadString(p, "id", 128);
                if (CurrentWebPage != "control" || _packageCheckState != "Completed" || _packageUpgradeRunning ||
                    !PackageUpdateCheck.IsListedPackage(packageId, _packageCheckReport))
                    throw new InvalidOperationException("Select a package from the latest WinGet report.");
                QueueDesktopDialog(() => UpgradePackageAsync(packageId));
                break;
            case "checkPackageUpdates":
                RequireOnly(p);
                if (CurrentWebPage != "control" || _packageCheckCancel is not null) throw new InvalidOperationException("Update check is unavailable.");
                _ = ExecuteUiOperationAsync(CheckPackageUpdatesAsync);
                break;
            case "cancelPackageUpdates":
                RequireOnly(p);
                _packageCheckCancel?.Cancel();
                break;
            case "refreshControlCenter":
                RequireOnly(p);
                _history.LoadHistory();
                _ = ExecuteUiOperationAsync(_apps.LoadAppsAsync);
                break;
            case "saveInventoryBaseline": RequireOnly(p); SaveWorkspaceBaseline(); break;
            case "compareInventoryBaseline": RequireOnly(p); _ = ExecuteUiOperationAsync(CompareWorkspaceBaselineAsync); break;
            case "saveAppGroup": RequireOnly(p, "name"); SaveWorkspaceGroup(ReadString(p, "name", 64)); break;
            case "applyAppGroup": RequireOnly(p, "name"); ApplyWorkspaceGroup(ReadString(p, "name", 64)); break;
            case "deleteAppGroup":
                RequireOnly(p, "name");
                _apps.RequireMaintenanceIdle();
                if (CurrentWebPage != "control") throw new InvalidOperationException("Control Center is closed.");
                _workspaceTools.DeleteGroup(ReadString(p, "name", 64));
                break;
            case "scanPortableFolder": RequireOnly(p); QueueDesktopDialog(FindPortableWorkspaceAsync); break;
            case "reviewPortableCandidate":
                RequireOnly(p, "index");
                _ = ExecuteUiOperationAsync(() => ReviewPortableWorkspaceAsync(ReadInt(p, "index", 0, 199)));
                break;
            case "exportWingetList": RequireOnly(p); QueueDesktopDialog(ExportWorkspaceWingetAsync); break;
            case "readWingetList": RequireOnly(p); QueueDesktopDialog(ReadWorkspaceWingetAsync); break;
            case "installWingetPackage": RequireOnly(p, "id"); InstallWorkspaceWinget(ReadString(p, "id", 128)); break;
            case "openControlFolder":
                OpenControlFolder(ControlCenterService.ReadFolderRequest(p));
                break;
            case "openWindowsAppsSettings":
                if (p.TryGetProperty("section", out _))
                {
                    RequireOnly(p, "section");
                    OpenHealthManagement(ReadString(p, "section", 20));
                }
                else
                {
                    RequireOnly(p);
                    LaunchControlTarget(new System.Diagnostics.ProcessStartInfo(ControlCenterService.WindowsAppsSettingsUri) { UseShellExecute = true });
                }
                break;
            case "pickWindowTarget":
                RequireOnly(p);
                _apps.RequireMaintenanceIdle();
                if (CurrentWebPage != "apps" || _apps.IsLoading || _apps.IsConfirmOpen || _apps.IsDetailsOpen ||
                    _apps.IsUnregisteredOpen || _apps.IsResidualOpen || _apps.IsProgressOpen || _main.IsSettingsOpen)
                    throw new InvalidOperationException(UiStrings.Get(_main.LanguageCode, "unregisteredBusy"));
                QueueDesktopDialog(PickWindowTargetAsync);
                break;
            case "reviewProgramFile":
                RequireOnly(p);
                _apps.RequireMaintenanceIdle();
                if (CurrentWebPage != "apps" || _apps.IsLoading || _apps.IsConfirmOpen || _apps.IsDetailsOpen ||
                    _apps.IsUnregisteredOpen || _apps.IsResidualOpen || _apps.IsProgressOpen || _main.IsSettingsOpen)
                    throw new InvalidOperationException(UiStrings.Get(_main.LanguageCode, "unregisteredBusy"));
                QueueDesktopDialog(ReviewProgramFileAsync);
                break;
            case "exportSupportReport": RequireOnly(p); QueueDesktopDialog(ExportSupportReportAsync); break;
            case "scanExtensions": RequireOnly(p); _ = ExecuteUiOperationAsync(ScanExtensionsAsync); break;
            case "openExtensionManager":
                OpenExtensionManager(p);
                break;
            case "scanStartupApps":
                RequireOnly(p);
                if (CurrentWebPage != "startup") throw new InvalidDataException("Startup apps page is not open.");
                if (!_startupLoading) _startupBatchResult = null;
                _ = ScanStartupAppsAsync();
                break;
            case "openStartupSettings":
                RequireOnly(p);
                LaunchControlTarget(new System.Diagnostics.ProcessStartInfo(StartupInventoryService.SettingsUri) { UseShellExecute = true });
                break;
            case "setStartupEnabled":
                RequireOnly(p, "id", "token", "enabled");
                await SetStartupEnabledAsync(ReadString(p, "id", 32768), ReadString(p, "token", 64), ReadBool(p, "enabled"));
                break;
            case "setStartupBatchEnabled":
                StartStartupBatch(p);
                break;
            case "exportApps": RequireOnly(p); QueueDesktopDialog(() => { ExportApps(); return Task.CompletedTask; }); break;
            case "refresh": RequireOnly(p); _ = ExecuteUiOperationAsync(_apps.LoadAppsAsync); break;
            case "search": RequireOnly(p, "value"); _apps.SearchText = ReadString(p, "value", 256); break;
            case "sort":
                RequireOnly(p, "value");
                var sort = ReadString(p, "value", 24);
                if (sort is not ("NameAsc" or "NameDesc" or "SizeAsc" or "SizeDesc" or "DateDesc" or "DateAsc" or "PublisherAsc")) throw new InvalidDataException("Sort mode is not supported.");
                _apps.SetSort(sort);
                break;
            case "category":
                RequireOnly(p, "value");
                var category = ReadString(p, "value", 24);
                _apps.SetCategory(category);
                break;
              case "selectAll":
                  RequireOnly(p, "selected", "scopeVersion");
                  if (ReadInt(p, "scopeVersion", 0, int.MaxValue) != _apps.SelectionScopeVersion)
                      throw new InvalidDataException("The visible application list changed. Select again.");
                  _apps.SelectAllVisible(ReadBool(p, "selected"));
                  break;
            case "selectApp":
                  RequireOnly(p, "appId", "selected", "scopeVersion");
                  if (ReadInt(p, "scopeVersion", 0, int.MaxValue) != _apps.SelectionScopeVersion)
                      throw new InvalidDataException("The visible application list changed. Select again.");
                var selectedApp = FindApp(ReadString(p, "appId", 512));
                  if (!_apps.Apps.Contains(selectedApp)) throw new InvalidDataException("The application is no longer visible.");
                selectedApp.IsBatchSelected = ReadBool(p, "selected") && selectedApp.CanUninstall;
                break;
            case "openDetails":
                RequireOnly(p, "appId");
                _apps.OpenDetails(FindApp(ReadString(p, "appId", 512)));
                break;
            case "closeDetails": RequireOnly(p); _apps.CloseDetails(); break;
            case "promptUninstall":
                RequireOnly(p, "appId");
                _apps.PromptUninstall(FindApp(ReadString(p, "appId", 512)));
                break;
            case "cancelConfirm": RequireOnly(p); _apps.CancelConfirm(); break;
            case "setUninstallOptions":
                RequireOnly(p, "quiet", "scanResiduals", "deepResiduals");
                var quiet = ReadBool(p, "quiet");
                var scanResiduals = ReadBool(p, "scanResiduals");
                _apps.IsQuietMode = quiet;
                _apps.AutoScanResiduals = scanResiduals;
                _apps.DeepResidualScan = p.TryGetProperty("deepResiduals", out _) && ReadBool(p, "deepResiduals");
                break;
            case "confirmUninstall":
                var singleOptions = ReadConfirmationOptions(p, "appId");
                if (_apps.ConfirmApp == null || !string.Equals(_apps.ConfirmApp.Id, ReadString(p, "appId", 512), StringComparison.Ordinal))
                    throw new InvalidDataException("The application confirmation is stale or does not match.");
                _ = ExecuteUiOperationAsync(singleOptions is { } single
                    ? () => _apps.ConfirmAndExecuteUninstallAsync(single.Protect, single.Review)
                    : _apps.ConfirmAndExecuteUninstallAsync);
                break;
            case "cancelProgress": RequireOnly(p); _apps.CancelProgress(); break;
            case "closeProgress": RequireOnly(p); _apps.CloseProgress(); break;
            case "stopBatch": RequireOnly(p); _apps.StopBatch(); break;
            case "retryQueueVerification": RequireOnly(p); await _apps.RetryQueueVerificationAsync(); break;
            case "reviewQueue": RequireOnly(p); _apps.MarkQueueForReview(); break;
            case "openQueueReview": RequireOnly(p); _apps.OpenQueueReview(); break;
            case "openAppxLog": RequireOnly(p, "operationId"); _apps.OpenAppxLog(ReadString(p, "operationId", 32)); break;
            case "acknowledgeQueueReview":
                var prepareRemaining = p.TryGetProperty("prepareRemaining", out _);
                RequireOnly(p, prepareRemaining ? ["queueId", "acknowledged", "prepareRemaining"] : ["queueId", "acknowledged"]);
                if (!ReadBool(p, "acknowledged")) throw new InvalidDataException("Explicit acknowledgment is required.");
                prepareRemaining = prepareRemaining && ReadBool(p, "prepareRemaining");
                _apps.AcknowledgeUnresolvedQueue(ReadString(p, "queueId", 128), prepareRemaining);
                if (prepareRemaining) { _workspacePage = null; _main.NavigateTo("AllApps"); }
                break;
            case "inventoryRendered":
                RequireOnly(p, "revision", "durationMs");
                _apps.RecordInventoryRendered(ReadInt(p, "revision", 0, int.MaxValue), ReadInt(p, "durationMs", 0, 60000));
                break;
            case "resolveRestore":
                RequireOnly(p, "promptId", "choice");
                _apps.ChooseRestoreDecision(ReadString(p, "promptId", 32), ReadString(p, "choice", 8));
                break;
            case "runBatch":
                var batchOptions = ReadConfirmationOptions(p, "appIds");
                if (_apps.SelectedCount == 0 || _apps.IsBatchRunning) throw new InvalidOperationException("Select one or more visible applications before starting a queue.");
                var ids = p.GetProperty("appIds");
                if (ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() is < 1 or > 1024 ||
                    ids.EnumerateArray().Any(value => value.ValueKind != JsonValueKind.String))
                    throw new InvalidDataException("The confirmation identity list is invalid.");
                var expectedIds = _apps.Apps.Where(app => app.IsBatchSelected && app.CanUninstall).Select(app => app.Id).ToHashSet(StringComparer.Ordinal);
                var confirmedIds = ids.EnumerateArray().Select(value => value.GetString()!).ToArray();
                if (confirmedIds.Length != expectedIds.Count || !expectedIds.SetEquals(confirmedIds))
                    throw new InvalidDataException("The selection changed. Review the confirmation again.");
                _ = ExecuteUiOperationAsync(batchOptions is { } batch
                    ? () => _apps.UninstallConfirmedSelectionAsync(batch.Protect, batch.Review)
                    : _apps.UninstallSelectedAsync);
                break;
            case "openResidualReview": RequireOnly(p); _apps.OpenQueueResidualReview(); break;
            case "selectResidual":
                  RequireOnly(p, "reviewId", "itemId", "selected");
                _apps.RequireOpenResidualReview(ReadString(p, "reviewId", 32));
                  var residualItemId = ReadString(p, "itemId", 32);
                  var residual = _apps.ResidualItems.SingleOrDefault(item => item.ReviewItemId == residualItemId)
                      ?? throw new InvalidDataException("The reviewed item is no longer available.");
                if (!residual.CanClean) throw new InvalidDataException("This residual candidate is informational and cannot be cleaned.");
                residual.IsSelected = ReadBool(p, "selected");
                break;
            case "selectAllResiduals": RequireOnly(p, "reviewId"); _apps.RequireOpenResidualReview(ReadString(p, "reviewId", 32)); _apps.SelectAllResiduals(); break;
              case "deselectBulkResiduals":
                  RequireOnly(p, "reviewId");
                  _apps.RequireOpenResidualReview(ReadString(p, "reviewId", 32));
                  _apps.DeselectBulkResiduals();
                  break;
            case "selectResidualGroup":
                var residualKind = p.TryGetProperty("kind", out _) ? ReadString(p, "kind", 16) : null;
                if (residualKind is not null && residualKind is not ("files" or "registry" or "system"))
                    throw new InvalidDataException("Unknown residual category.");
                if (residualKind is null) RequireOnly(p, "reviewId", "appId", "selected");
                else RequireOnly(p, "reviewId", "appId", "selected", "kind");
                _apps.SelectResidualGroup(ReadString(p, "reviewId", 32), ReadString(p, "appId", 512), ReadBool(p, "selected"), residualKind);
                break;
            case "deselectAllResiduals": RequireOnly(p, "reviewId"); _apps.RequireOpenResidualReview(ReadString(p, "reviewId", 32)); _apps.DeselectAllResiduals(); break;
            case "skipResiduals": RequireOnly(p, "reviewId"); _apps.RequireOpenResidualReview(ReadString(p, "reviewId", 32)); _apps.SkipResidualCleanup(); break;
            case "cancelHistoryScan":
                RequireOnly(p, "scanId"); _apps.CancelHistoryScan(ReadString(p, "scanId", 32)); break;
            case "stopResidualCleanup":
                RequireOnly(p, "reviewId"); _apps.StopResidualCleanup(ReadString(p, "reviewId", 32)); break;
            case "deleteReviewedResiduals":
                RequireOnly(p, "reviewId", "selectionVersion", "confirmed");
                var residualReviewId = ReadString(p, "reviewId", 32);
                var selectionVersion = ReadInt(p, "selectionVersion", 0, int.MaxValue);
                _apps.RequireCurrentResidualReview(residualReviewId, selectionVersion, ReadBool(p, "confirmed"));
                _ = ExecuteUiOperationAsync(() => _apps.DeleteQueueResidualsAsync(residualReviewId, selectionVersion));
                break;
            case "restoreQuarantine": RequireOnly(p); _apps.RequireMaintenanceIdle(); QueueDesktopDialog(() => _main.RestoreQuarantineCommand.ExecuteAsync(null)); break;
            case "reviewPendingDeletion": RequireOnly(p); _apps.RequireMaintenanceIdle(); QueueDesktopDialog(_main.ReviewPendingDeletionAsync); break;
            case "setLanguage":
                RequireOnly(p, "code");
                var lang = ReadString(p, "code", 8);
                if (lang is not ("en" or "ar")) throw new InvalidDataException("Language is not supported.");
                _main.LanguageCode = lang;
                break;
            case "setReduceMotion":
                RequireOnly(p, "enabled");
                _main.ReduceMotion = ReadBool(p, "enabled");
                break;
            case "setQueueProtection":
                RequireOnly(p, "enabled");
                _main.ProtectBeforeUninstall = ReadBool(p, "enabled");
                break;
            case "setUninstallTimeout":
                RequireOnly(p, "seconds");
                if (!_main.IsSettingsOpen) throw new InvalidOperationException("Settings are closed.");
                _main.UninstallWaitSeconds = ReadInt(p, "seconds", UninstallService.MinimumWaitSeconds, UninstallService.MaximumWaitSeconds);
                break;
            case "openSystemRestore":
                RequireOnly(p);
                _apps.OpenSystemRestoreCommand.Execute(null);
                break;
            case "openHistoryLog":
                RequireOnly(p, "id");
                if (CurrentWebPage != "history" || !_history.IsDetailsOpen || _history.SelectedItem is not { } selected ||
                    selected.Record.Id != ReadInt(p, "id", 1, int.MaxValue)) throw new InvalidOperationException("History selection changed.");
                _apps.OpenAppxLogFile(selected.AppxOperationId);
                break;
            case "searchHistory":
                RequireOnly(p, "value");
                if (CurrentWebPage != "history") throw new InvalidOperationException("History is closed.");
                _history.Search = ReadString(p, "value", 256);
                break;
            case "exportHistory":
                RequireOnly(p);
                if (CurrentWebPage != "history") throw new InvalidOperationException("History is closed.");
                QueueDesktopDialog(ExportHistoryAsync);
                break;
            case "loadHistory": RequireOnly(p); _history.LoadHistory(); break;
            case "changeHistoryPage":
                RequireOnly(p, "direction", "page");
                if (CurrentWebPage != "history" || ReadInt(p, "page", 1, int.MaxValue) != _history.PageNumber)
                    throw new InvalidDataException("The history page has changed.");
                switch (ReadString(p, "direction", 5))
                {
                    case "older": _history.OpenOlderPage(); break;
                    case "newer": _history.OpenNewerPage(); break;
                    default: throw new InvalidDataException("Unsupported history page direction.");
                }
                break;
            case "setShowTestRecords": RequireOnly(p, "value"); _history.ShowTestRecords = ReadBool(p, "value"); break;
            case "openHistoryDetails":
                RequireOnly(p, "id");
                if (_history.IsReading) throw new InvalidDataException(_history.PageNotice);
                var id = ReadInt(p, "id", 1, int.MaxValue);
                _history.OpenDetails(_history.Records.FirstOrDefault(x => x.Record.Id == id) ?? throw new InvalidDataException("History row no longer exists."));
                break;
            case "closeHistoryDetails": RequireOnly(p); _history.CloseDetails(); break;
            case "rescanHistoryResiduals":
                RequireOnly(p, "id", "deep");
                if (CurrentWebPage != "history" || _history.IsReading) throw new InvalidDataException("History page is not ready.");
                var rescanId = ReadInt(p, "id", 1, int.MaxValue);
                var rescanRecord = _history.Records.FirstOrDefault(x => x.Record.Id == rescanId)?.Record
                    ?? throw new InvalidDataException("History row no longer exists.");
                if (!ResidualHistoryIdentity.TryRestore(rescanRecord, out _, checkRegistration: false))
                    throw new InvalidDataException(UiStrings.Get(_main.LanguageCode, "residualHistoryRescanUnavailable"));
                var deepRescan = ReadBool(p, "deep");
                _history.CloseDetails();
                _ = ExecuteUiOperationAsync(async () =>
                {
                    try { await _apps.RescanHistoryResidualsAsync(rescanId, deepRescan); }
                    finally { await _history.RefreshRecordAsync(rescanId); }
                });
                break;
            case "clearHistory":
                RequireOnly(p);
                if (_history.Search.Length != 0) throw new InvalidOperationException("Clear the history filter first.");
                QueueDesktopDialog(() => { _history.ClearAllHistory(); return Task.CompletedTask; });
                break;
            case "openSettings": RequireOnly(p); _main.OpenSettings(); break;
            case "closeSettings": RequireOnly(p); _main.CloseSettings(); break;
            case "openProductWebsite":
                RequireOnly(p);
                LaunchControlTarget(ProductWebsite.CreateLaunchInfo());
                break;
            default: throw new InvalidDataException("Operation is not authorized.");
        }
    }

    private InstalledApp FindApp(string id) => _apps.Apps.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal))
        ?? throw new InvalidDataException("Application is not in the current visible list.");

    private ControlCenterService.SourceInfo[] ControlSources() => _apps.DiscoveryDiagnostics.Select(source => new ControlCenterService.SourceInfo(
        source.Source, source.Scanned, source.Accepted, source.Errors, source.SourceErrors, source.TimedOut, source.Cancelled,
        source.ElapsedMs, ControlCenterService.ClassifySource(source.Accepted, source.Errors, source.SourceErrors, source.TimedOut, source.Cancelled))).ToArray();

    private ControlCenterService.RuntimeInfo ControlRuntime() => ControlCenterService.GetRuntimeInfo(Browser.CoreWebView2?.Environment.BrowserVersionString);

    private void OpenControlFolder(string destination)
    {
        var dataRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinUninstaller");
        var folder = ControlCenterService.ResolveFolder(destination, dataRoot, AppContext.BaseDirectory);
        Directory.CreateDirectory(folder);
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
        { UseShellExecute = true };
        start.ArgumentList.Add(folder);
        LaunchControlTarget(start);
    }

    private void LaunchControlTarget(System.Diagnostics.ProcessStartInfo start)
    {
        try { using var process = System.Diagnostics.Process.Start(start); }
        catch (Exception ex)
        {
            WriteWebLog("Control Center launch failed: " + ex);
            throw new InvalidOperationException(UiStrings.Get(_main.LanguageCode, "controlLaunchFailed"), ex);
        }
    }

    private bool _dialogPending;
    private void QueueDesktopDialog(Func<Task> action)
    {
        _dialogPending = true;
        // Acknowledge before opening a native modal picker. User time spent in
        // that picker must not be reported as a failed WebView request timeout.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(async () =>
        {
            try { if (!_closed) await ExecuteUiOperationAsync(action); }
            finally { _dialogPending = false; }
        }));
    }

    private async Task PickWindowTargetAsync()
    {
        var previousState = WindowState;
        string? path;
        try
        {
            WindowState = WindowState.Minimized;
            await Task.Delay(200);
            if (_closed) return;
            path = WindowTargetPicker.Pick(_main.LanguageCode == "ar");
        }
        finally
        {
            if (!_closed) { WindowState = previousState; Activate(); }
        }
        if (!_closed && path is not null) _apps.ReviewWindowTarget(path);
    }

    private async Task ReviewProgramFileAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = UiStrings.Get(_main.LanguageCode, "programFileTitle"),
            Filter = "EXE (*.exe)|*.exe",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true && !_closed)
            await _apps.PromptUninstallFromExecutableAsync(dialog.FileName);
    }

    private async Task ExportSupportReportAsync()
    {
        var dialog = new SaveFileDialog
        {
            Title = UiStrings.Get(_main.LanguageCode, "controlReportTitle"),
            Filter = "JSON (*.json)|*.json", AddExtension = true, DefaultExt = ".json",
            FileName = "Uninstaller77-Support-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + ".json"
        };
        if (dialog.ShowDialog(this) != true) return;
        var include = _history.ShowTestRecords;
        var count = await _history.ReadReportCountAsync(include);
        if (_closed) return;
        var report = ControlCenterService.SerializeSupportReport(ControlRuntime(),
            new(_apps.HasConfirmedInventory, _apps.InventoryState, _apps.TotalCount, ControlSources()),
            new(_apps.IsBatchRunning, _apps.HasPendingQueueReview, _apps.BatchState.ToString(), _apps.BatchTotal,
                _apps.BatchCompleted, _apps.BatchSuccessful, _apps.BatchFailed, _apps.BatchSkipped),
            count, include);
        await File.WriteAllTextAsync(dialog.FileName, report, new UTF8Encoding(false));
        _apps.SetWebNotice(UiStrings.Get(_main.LanguageCode, "controlReportSaved"));
    }

    private async Task ScanExtensionsAsync()
    {
        if (_extensionLoading) return;
        _extensionLoading = true;
        _extensionScanError = null;
        _extensionDiagnosticCount = 0;
        ScheduleState();
        try
        {
            var inventory = await Task.Run(() =>
            {
                var diagnostics = new List<BrowserExtensionInventoryService.ScanDiagnostic>();
                var scanned = BrowserExtensionInventoryService.ScanCurrentUser(diagnostics.Add);
                var installed = scanned.Select(item => item.Browser).Distinct(StringComparer.Ordinal)
                    .Where(browser => BrowserExtensionManager.FindExecutable(browser) is not null).ToHashSet(StringComparer.Ordinal);
                var items = scanned.Select(item => !item.IsPolicyManaged && installed.Contains(item.Browser) && BrowserExtensionManager.IsSupportedProfile(item.Browser, item.Profile)
                    ? item with { ManagementCapability = "Browser" } : item).ToArray();
                return (Browsers: BrowserExtensionInventoryService.DetectCurrentUserBrowsers(), Items: items, Diagnostics: diagnostics);
            });
            _detectedBrowsers = inventory.Browsers;
            _extensions = inventory.Items;
            _extensionDiagnosticCount = inventory.Diagnostics.Count;
            foreach (var diagnostic in inventory.Diagnostics)
                WriteWebLog($"Extension inventory incomplete: browser={diagnostic.Browser}; stage={diagnostic.Stage}; failure={diagnostic.Failure}");
            _extensionsScanned = true;
            if (_extensionDiagnosticCount > 0 && _extensions.Length == 0)
            {
                _extensionsScanned = false;
                _extensionScanError = "Incomplete";
            }
        }
        catch (Exception ex)
        {
            _extensions = [];
            _detectedBrowsers = Array.Empty<string>();
            _extensionsScanned = false;
            _extensionScanError = "Failed";
            WriteWebLog($"Extension inventory failed: {ex}");
        }
        finally { _extensionLoading = false; ScheduleState(); }
    }

    private void OpenExtensionManager(JsonElement payload)
    {
        RequireOnly(payload, "browser", "profile", "ids");
        var browser = ReadString(payload, "browser", 40);
        var profile = ReadString(payload, "profile", 128);
        if (CurrentWebPage != "extensions" || _extensionLoading || !_extensionsScanned ||
            !BrowserExtensionManager.IsSupportedProfile(browser, profile) || !payload.TryGetProperty("ids", out var ids) ||
            ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() is < 1 or > 500)
            throw new InvalidOperationException(UiStrings.Get(_main.LanguageCode, "extensionManagerFailed"));

        var requested = new HashSet<string>(StringComparer.Ordinal);
        var available = _extensions.Where(item => item.Browser == browser && item.Profile == profile &&
            item.ManagementCapability == "Browser" && !item.IsPolicyManaged).ToLookup(item => item.Id, StringComparer.Ordinal);
        foreach (var value in ids.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } id || !(browser == "Firefox" ? BrowserExtensionManager.IsFirefoxId(id) : BrowserExtensionManager.IsExtensionId(id)) ||
                !requested.Add(id) || !available[id].Any(item => browser == "Firefox"
                    ? BrowserExtensionInventoryService.FirefoxStillPresent(profile, id)
                    : File.Exists(Path.Combine(item.InstallationLocation, "manifest.json"))))
                throw new InvalidOperationException(UiStrings.Get(_main.LanguageCode, "extensionManagerFailed"));
        }

        try
        {
            using var process = System.Diagnostics.Process.Start(BrowserExtensionManager.CreateLaunch(browser, profile,
                requested.Count == 1 ? requested.Single() : null));
            if (process is null) throw new InvalidOperationException("Browser launch did not return a process.");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException(UiStrings.Get(_main.LanguageCode, "extensionManagerFailed"), ex);
        }
    }

    private async Task SetStartupEnabledAsync(string id, string token, bool enabled)
    {
        if (CurrentWebPage != "startup" || _startupLoading || _startupInventory?.Items.FirstOrDefault(item => item.Id == id) is not { } entry)
            throw new InvalidOperationException(UiStrings.Get(_main.LanguageCode, "startupChangeFailed"));
        _startupBatchResult = null;
        _startupLoading = true;
        ScheduleState();
        try
        {
            await Task.Run(() => StartupInventoryService.SetEnabled(entry, token, enabled));
        }
        catch (Exception ex) when (StartupInventoryService.IsChangeFailure(ex))
        {
            throw new InvalidOperationException(UiStrings.Get(_main.LanguageCode, "startupChangeFailed"), ex);
        }
        finally
        {
            _startupLoading = false;
            await ScanStartupAppsAsync();
        }
    }

    private void StartStartupBatch(JsonElement payload)
    {
        RequireOnly(payload, "snapshotId", "indices", "enabled");
        var failureMessage = UiStrings.Get(_main.LanguageCode, "startupChangeFailed");
        if (CurrentWebPage != "startup" || _startupLoading || _startupFailed || _startupInventory is not { } inventory ||
            !payload.TryGetProperty("indices", out var selection) || selection.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException(failureMessage);

        var indices = new List<int>();
        foreach (var value in selection.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var index))
                throw new InvalidDataException(failureMessage);
            indices.Add(index);
        }

        var enabled = ReadBool(payload, "enabled");
        StartupInventoryService.Entry[] entries;
        try { entries = StartupInventoryService.ResolveBatch(inventory, ReadString(payload, "snapshotId", 32), indices, enabled); }
        catch (InvalidOperationException ex) { throw new InvalidOperationException(failureMessage, ex); }
        _ = ExecuteUiOperationAsync(() => ApplyStartupBatchAsync(entries, enabled));
    }

    private async Task ApplyStartupBatchAsync(StartupInventoryService.Entry[] entries, bool enabled)
    {
        _startupBatchResult = null;
        _startupLoading = true;
        ScheduleState();
        try
        {
            _startupBatchResult = await Task.Run(() => StartupInventoryService.ApplyBatch(entries, enabled,
                StartupInventoryService.SetEnabled, ex => WriteWebLog($"Startup batch item failed: {ex}")));
        }
        finally
        {
            _startupLoading = false;
            await ScanStartupAppsAsync();
        }
    }

    private async Task ScanStartupAppsAsync()
    {
        if (_startupLoading) return;
        _startupLoading = true;
        _startupFailed = false;
        ScheduleState();
        try
        {
            _startupInventory = await Task.Run(StartupInventoryService.Scan);
        }
        catch (Exception ex)
        {
            _startupFailed = true;
            WriteWebLog($"Startup inventory failed: {ex}");
        }
        finally
        {
            _startupLoading = false;
            ScheduleState();
        }
    }

    private async Task ExportHistoryAsync()
    {
        if (!_history.CanExport) return;
        var search = _history.Search;
        var include = _history.ShowTestRecords;
        var picker = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CSV (*.csv)|*.csv", FileName = "Uninstaller77-history.csv", AddExtension = true
        };
        if (picker.ShowDialog(this) != true) return;
        if (_closed || !_history.CanExport || search != _history.Search || include != _history.ShowTestRecords) return;
        var records = await _history.ExportRowsAsync();
        var path = picker.FileName;
        await Task.Run(() =>
        {
            var rows = records.Select(record => string.Join(',', new[] {record.AppName, record.Publisher,
            record.Version, record.UninstallDate, record.Outcome, record.InstallerType,
            record.ObservedExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture), record.ResidualStatus, record.Notes}
            .Select(CsvExportService.Cell)));
            File.WriteAllLines(path, rows.Prepend("Name,Publisher,Version,Date,Outcome,Engine,ExitCode,ResidualStatus,Notes"), new UTF8Encoding(true));
        });
    }

    private void ExportApps()
    {
        if (CurrentWebPage != "apps" || !_apps.CanExportCurrentInventory) throw new InvalidOperationException(_apps.InventoryExportNotice);
        var revision = _apps.InventoryRevision;
        var picker = new Microsoft.Win32.SaveFileDialog
        {
            Title = _main.LanguageCode == "ar" ? "تصدير النتائج المفلترة" : "Export filtered results",
            Filter = "CSV (*.csv)|*.csv", FileName = "Uninstaller77-filtered-programs.csv", AddExtension = true
        };
        var rows = CsvExportService.FilteredResults(_apps.Apps);
        if (picker.ShowDialog(this) != true) return;
        if (!_apps.CanExportCurrentInventory || revision != _apps.InventoryRevision)
            throw new InvalidOperationException(_apps.InventoryExportNotice);
        File.WriteAllLines(picker.FileName, rows, new UTF8Encoding(true));
        _apps.SetWebNotice(_main.LanguageCode == "ar" ? $"تم تصدير {rows.Count - 1} من النتائج المفلترة." : $"Exported {rows.Count - 1} filtered results.", false);
    }

    private static (bool Protect, bool Review)? ReadConfirmationOptions(JsonElement payload, string identity)
    {
        if (payload.TryGetProperty("protect", out _) || payload.TryGetProperty("review", out _))
        {
            RequireOnly(payload, identity, "protect", "review");
            return (ReadBool(payload, "protect"), ReadBool(payload, "review"));
        }
        RequireOnly(payload, identity);
        return null;
    }

    private static void RequireOnly(JsonElement payload, params string[] fields)
    {
        var actual = payload.EnumerateObject().Select(x => x.Name).ToArray();
        if (actual.Length != fields.Length || actual.Distinct(StringComparer.Ordinal).Count() != actual.Length ||
            fields.Any(field => !actual.Contains(field, StringComparer.Ordinal)))
            throw new InvalidDataException("Operation payload has missing or unexpected fields.");
    }
    private static string ReadString(JsonElement payload, string name, int maxLength)
    {
        if (!payload.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) throw new InvalidDataException("A string parameter is required.");
        var result = value.GetString() ?? "";
        if (result.Length > maxLength || result.Contains('\0')) throw new InvalidDataException("A string parameter is invalid or too long.");
        return result;
    }
    private static bool ReadBool(JsonElement payload, string name) => payload.TryGetProperty(name, out var value) &&
        value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : throw new InvalidDataException("A boolean parameter is required.");
    private static int ReadInt(JsonElement payload, string name, int min, int max)
    {
        if (!payload.TryGetProperty(name, out var value) || !value.TryGetInt32(out var result) || result < min || result > max)
            throw new InvalidDataException("An integer parameter is outside the allowed range.");
        return result;
    }

    private static readonly object WebLogLock = new();
    private static void WriteWebLog(string message)
    {
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinUninstaller", "Logs");
            Directory.CreateDirectory(folder);
            lock (WebLogLock) File.AppendAllText(Path.Combine(folder, "webview.log"), $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch { }
    }

    private async Task ExecuteUiOperationAsync(Func<Task> operation)
    {
        try { await operation(); }
        catch (Exception ex) { _apps.SetWebNotice(ex.Message, true); WriteWebLog(ex.ToString()); }
        finally { ScheduleState(); }
    }
}
