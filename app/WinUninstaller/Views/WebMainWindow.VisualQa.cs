using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace WinUninstaller.Views;

public partial class WebMainWindow
{
    private static readonly JsonSerializerOptions QaReportOptions = new() { WriteIndented = true };
    private bool _visualQaStarted;
    private async Task RunVisualQaAsync()
    {
#if DEBUG
        if (Environment.GetCommandLineArgs().Contains("--residual-qa"))
        { await RunResidualQaAsync(); return; }
        if (Environment.GetCommandLineArgs().Contains("--confirm-progress-qa"))
        { await RunConfirmProgressQaAsync(); return; }
        if (Environment.GetCommandLineArgs().Contains("--progress-qa"))
        { await RunProgressQaAsync(); return; }
#endif
        if (Environment.GetCommandLineArgs().Contains("--ui-phase11-test"))
        { await RunPhase11QaAsync(); return; }
        if (Environment.GetCommandLineArgs().Contains("--ui-attention-test"))
        { await RunAttentionQaAsync(); return; }
        if (_visualQaStarted || !Environment.GetCommandLineArgs().Contains("--visual-qa")) return;
        _visualQaStarted = true;
        var audit = Environment.GetCommandLineArgs().Contains("--audit-qa");
        var reportRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinUninstaller", "VisualQA", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + "-" + Environment.ProcessId);
        var folder = Path.Combine(reportRoot, "SCREENSHOTS");
        Directory.CreateDirectory(folder);
        var checks = new List<object>();
        var originalLanguage = _main.LanguageCode;
        var originalMotion = _main.ReduceMotion;
        try
        {
            await Task.Delay(200);
            if (_apps.IsLoading && !_apps.HasConfirmedInventory) await Capture("loading-initial");
            for (var attempt = 0; attempt < 150 && _apps.IsLoading; attempt++) await Task.Delay(100);
            if (!_apps.HasConfirmedInventory) throw new InvalidOperationException("Visual QA inventory failed; no synthetic inventory substituted.");
            foreach (var size in new[] { (1920,1080), (1366,768), (1280,800) })
            foreach (var language in new[] { "en", "ar" })
            {
                WindowState = WindowState.Normal; Width = size.Item1; Height = size.Item2; Left = 0; Top = 0;
                _main.LanguageCode = language; _workspacePage = null; _main.NavigateTo("AllApps");
                _apps.SearchText = ""; _apps.SelectAllVisible(false);
                ScheduleState(); await Task.Delay(450);
                var suffix = $"{language}-{size.Item1}x{size.Item2}";
                await Capture("programs-list-" + suffix);
                if (_apps.Apps.FirstOrDefault() is { } first)
                {
                    _apps.OpenDetails(first);
                    ScheduleState(); await Task.Delay(400);
                    await Capture("details-" + suffix);
                    _apps.CloseDetails();
                }
                foreach (var app in _apps.Apps.Where(a => a.CanUninstall).Take(3)) app.IsBatchSelected = true;
                ScheduleState(); await Task.Delay(150);
                await Browser.CoreWebView2.ExecuteScriptAsync("document.querySelector('.bulk-remove-button:not(:disabled)')?.click()");
                await Task.Delay(350);
                if (await Browser.CoreWebView2.ExecuteScriptAsync("!!document.querySelector('[data-flow=confirmation]')") != "true")
                    checks.Add(new { failure = "Confirmation did not open: " + suffix });
                await Capture("confirmation-" + suffix);
                // Close the confirmation only. Never click its destructive primary action.
                await Browser.CoreWebView2.ExecuteScriptAsync("document.querySelector('[data-flow=confirmation] .ud-actions .button.quiet')?.click()");
                _apps.SelectAllVisible(false);
                _main.IsSettingsOpen = true; ScheduleState(); await Task.Delay(600);
                await Capture("settings-" + suffix);
                _main.IsSettingsOpen = false;
                if (audit || size.Item1 == 1920)
                {
                    foreach (var page in new[] { "BrowserExtensions", "StartupApps", "InstallMonitor", "SoftwareHealth", "ControlCenter", "WindowsApps", "ThirdPartyApps", "RecentApps", "LargeApps", "History" })
                    {
                        if (page == "BrowserExtensions") { _workspacePage = page; if (!_extensionsScanned) await ScanExtensionsAsync(); }
                        else if (page is "StartupApps" or "InstallMonitor" or "SoftwareHealth" or "ControlCenter")
                        {
                            _workspacePage = page;
                            if (page == "StartupApps" && _startupInventory is null) await ScanStartupAppsAsync();
                            if (page == "InstallMonitor") await LoadInstallationLogsAsync();
                            if (page == "ControlCenter") _history.LoadHistory();
                        }
                        else { _workspacePage = null; _main.NavigateTo(page); }
                        ScheduleState(); await Task.Delay(550);
                        await Capture(page.ToLowerInvariant() + "-" + suffix);
                    }
                }
            }
            _main.LanguageCode = "en"; _workspacePage = null; _main.NavigateTo("AllApps");
            _apps.SearchText = "7-Zip"; ScheduleState(); await Task.Delay(300);
            await Capture("search-en");
            _apps.SearchText = ""; _main.ReduceMotion = false;
            Width = 1366; Height = 768; ScheduleState(); await Task.Delay(300);
            _performanceAction = "Scroll";
            for (var step = 0; step < 10; step++)
            { await Browser.CoreWebView2.ExecuteScriptAsync("document.querySelector('.virtual-scroll')?.scrollBy(0,220)"); await Task.Delay(250); }
            _performanceAction = "Sort";
            for (var step = 0; step < 8; step++) { _apps.SetSort(step % 2 == 0 ? "NameDesc" : "NameAsc"); await Task.Delay(350); }
            _performanceAction = "Search";
            foreach (var term in new[] { "7", "7-Z", "7-Zip", "Microsoft", "Visual", "" }) { _apps.SearchText = term; await Task.Delay(400); }
            // Hover still needs actual pointer input; CSS :hover cannot be proven by a DOM class.
            _performanceAction = "Idle";
            await Capture("performance-ready-for-pointer");
            _performanceAction = "Idle";
            _apps.ShowSyntheticQueuePreview(); ScheduleState(); await Task.Delay(350);
            await Capture("progress-explicit-synthetic-preview-en");
            _main.LanguageCode = "ar"; ScheduleState(); await Task.Delay(250);
            await Capture("progress-explicit-synthetic-preview-ar");
            _apps.CloseProgress();
        }
        catch (Exception ex) { checks.Add(new { failure = ex.ToString() }); WriteWebLog("Visual QA failed: " + ex); }
        finally
        {
            _apps.SearchText = ""; _apps.SelectAllVisible(false);
            _main.IsSettingsOpen = false; _main.LanguageCode = originalLanguage; _main.ReduceMotion = originalMotion;
            _workspacePage = null; _main.NavigateTo("AllApps"); ScheduleState();
            File.WriteAllText(Path.Combine(reportRoot, "visual-matrix.json"), JsonSerializer.Serialize(checks, QaReportOptions));
            if (Environment.GetCommandLineArgs().Contains("--ui-phase13-test")) Close();
        }

        async Task Capture(string name)
        {
            using (var stream = File.Create(Path.Combine(folder, name + ".png")))
                await Browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
            var layout = await Browser.CoreWebView2.ExecuteScriptAsync("JSON.stringify({language:document.documentElement.lang,direction:document.documentElement.dir,viewport:[innerWidth,innerHeight],horizontalOverflow:document.body.scrollWidth>innerWidth,sidebarLeft:document.querySelector('.sidebar')?.getBoundingClientRect().left,sidebarRight:document.querySelector('.sidebar')?.getBoundingClientRect().right,brandIconLoaded:(()=>{let i=document.querySelector('.brand-mark img');return !!i?.complete && i.naturalWidth>0})(),dialog:document.querySelector('[role=dialog]')?.getAttribute('aria-label')||null,errors:window.__winUninstallerDiagnostics?.errors||[]})");
            checks.Add(new { name, configuredWidth = Width, configuredHeight = Height, browserWidth = Browser.ActualWidth,
                browserHeight = Browser.ActualHeight, layout });
        }
    }

#if DEBUG
    private async Task RunResidualQaAsync()
    {
        if (_visualQaStarted) return;
        _visualQaStarted = true;
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinUninstaller", "ResidualQA", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + "-" + Environment.ProcessId);
        Directory.CreateDirectory(folder);
        try
        {
            foreach (var language in new[] { "ar", "en" })
            {
                _main.LanguageCode = language;
                _apps.ShowSyntheticResidualReviewPreview();
                ScheduleState(); await Task.Delay(500);
                var collapsed = await Browser.CoreWebView2.ExecuteScriptAsync("JSON.stringify({groups:document.querySelectorAll('.residual-group').length,openGroups:document.querySelectorAll('.residual-group[open]').length,selected:document.querySelectorAll('.ud-item input:checked').length,eligible:document.querySelectorAll('.ud-item input').length,found:document.querySelectorAll('.ud-item').length,deleteDisabled:document.querySelector('.ud-residual-footer .residual-danger')?.disabled})");
                File.WriteAllText(Path.Combine(folder, "collapsed-" + language + ".json"), collapsed);
                using (var image = File.Create(Path.Combine(folder, "collapsed-" + language + ".png")))
                    await Browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, image);
                await Browser.CoreWebView2.ExecuteScriptAsync("(() => { const group=document.querySelector('.residual-group'); group.open=true; const list=document.querySelector('[data-flow=residual] .ud-body'); list.scrollTop=list.scrollHeight; })()");
                await Task.Delay(200);
                var scrolled = await Browser.CoreWebView2.ExecuteScriptAsync("(() => {const dialog=document.querySelector('[data-flow=residual]'),head=dialog.querySelector('.ud-header').getBoundingClientRect(),list=dialog.querySelector('[data-flow=residual] .ud-body').getBoundingClientRect(),foot=dialog.querySelector('.ud-residual-footer').getBoundingClientRect();return JSON.stringify({scrollTop:dialog.querySelector('[data-flow=residual] .ud-body').scrollTop,scrollHeight:dialog.querySelector('[data-flow=residual] .ud-body').scrollHeight,clientHeight:dialog.querySelector('[data-flow=residual] .ud-body').clientHeight,headVisible:head.top>=0&&head.bottom<=innerHeight,footerVisible:foot.top>=0&&foot.bottom<=innerHeight,listBetween:head.bottom<=list.top&&list.bottom<=foot.top,pathVisible:[...dialog.querySelectorAll('.ud-item summary bdi')].some(p=>{const r=p.getBoundingClientRect();return r.top>=list.top&&r.bottom<=list.bottom})})})()");
                File.WriteAllText(Path.Combine(folder, "scrolled-" + language + ".json"), scrolled);
                using (var image = File.Create(Path.Combine(folder, "scrolled-" + language + ".png")))
                    await Browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, image);
            }
            File.WriteAllText(Path.Combine(folder, "completed.txt"), "Synthetic long Dropbox review. No deletion action invoked.");
        }
        catch (Exception ex) { File.WriteAllText(Path.Combine(folder, "error.txt"), ex.ToString()); WriteWebLog("Residual QA failed: " + ex); }
        finally { if (Environment.GetCommandLineArgs().Contains("--ui-phase13-test")) Close(); }
    }

    private async Task RunConfirmProgressQaAsync()
    {
        if (_visualQaStarted) return;
        _visualQaStarted = true;
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinUninstaller", "DialogQA", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + "-" + Environment.ProcessId);
        Directory.CreateDirectory(folder);
        try
        {
            for (var attempt = 0; attempt < 150 && _apps.IsLoading; attempt++) await Task.Delay(100);
            if (!_apps.HasConfirmedInventory || _apps.Apps.Count < 3) throw new InvalidOperationException("Three real inventory rows were unavailable for read-only confirmation QA.");
            foreach (var language in new[] { "ar", "en" })
            {
                _main.LanguageCode = language;
                _apps.SelectAllVisible(false);
                foreach (var app in _apps.Apps.Where(a => a.CanUninstall).Take(3)) app.IsBatchSelected = true;
                ScheduleState(); await Task.Delay(400);
                var clicked = await Browser.CoreWebView2.ExecuteScriptAsync("(() => { const button=document.querySelector('.bulk-remove-button:not(:disabled)'); if (!button) return false; button.click(); return true; })()");
                if (clicked != "true") throw new InvalidOperationException("Confirmation launcher was unavailable.");
                await Task.Delay(350);
                var confirmation = await Browser.CoreWebView2.ExecuteScriptAsync("JSON.stringify({title:document.querySelector('[data-flow=confirmation] .ud-body>p')?.textContent,rows:document.querySelectorAll('[data-flow=confirmation] .ud-row').length,options:[...document.querySelectorAll('[data-flow=confirmation] .ud-options input[type=checkbox]')].map(input=>input.checked),protectionVisible:!!document.querySelector('[data-flow=confirmation] .ud-options .option-row:first-child input[type=checkbox]'),actions:document.querySelectorAll('[data-flow=confirmation]>.ud-actions button').length})");
                File.WriteAllText(Path.Combine(folder, "confirmation-" + language + ".json"), confirmation);
                using (var image = File.Create(Path.Combine(folder, "confirmation-" + language + ".png")))
                    await Browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, image);
                await Browser.CoreWebView2.ExecuteScriptAsync("document.querySelector('[data-flow=confirmation]>.ud-actions .button.quiet')?.click()");
                _apps.SelectAllVisible(false);
                _apps.ShowSyntheticQueuePreview(true, 3);
                ScheduleState(); await Task.Delay(450);
                var progress = await Browser.CoreWebView2.ExecuteScriptAsync("(() => {const ring=document.querySelector('.ud-identity')?.getBoundingClientRect(),status=document.querySelector('.ud-status strong')?.getBoundingClientRect(),button=document.querySelector('.ud-actions button')?.getBoundingClientRect();return JSON.stringify({cards:document.querySelectorAll('.ud-list .ud-row').length,rings:document.querySelectorAll('.ud-identity').length,footerButtons:document.querySelectorAll('.ud-actions button').length,allVisible:!!ring&&!!status&&!!button&&ring.top>=0&&ring.bottom<status.top&&status.bottom<button.top&&button.bottom<=innerHeight,status:document.querySelector('.ud-status strong')?.textContent})})()");
                File.WriteAllText(Path.Combine(folder, "progress-3-" + language + ".json"), progress);
                using (var image = File.Create(Path.Combine(folder, "progress-3-" + language + ".png")))
                    await Browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, image);
                _apps.ShowSyntheticQueuePreview(false, 3);
                _apps.CloseProgress(); ScheduleState(); await Task.Delay(250);
            }
            File.WriteAllText(Path.Combine(folder, "completed.txt"), "Read-only confirmation; synthetic command-free progress. No uninstall command launched.");
        }
        catch (Exception ex) { File.WriteAllText(Path.Combine(folder, "error.txt"), ex.ToString()); WriteWebLog("Dialog QA failed: " + ex); }
        finally { if (Environment.GetCommandLineArgs().Contains("--ui-phase13-test")) Close(); }
    }

    private async Task RunProgressQaAsync()
    {
        if (_visualQaStarted) return;
        _visualQaStarted = true;
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinUninstaller", "ProgressQA", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + "-" + Environment.ProcessId);
        Directory.CreateDirectory(folder);
        try
        {
            foreach (var language in new[] { "en", "ar" })
            foreach (var count in new[] { 2, 3 })
            {
                _main.LanguageCode = language;
                _apps.ShowSyntheticQueuePreview(true, count);
                ScheduleState(); await Task.Delay(500);
                await Capture($"progress-{count}-{language}");
                _apps.ShowSyntheticQueuePreview(false, count);
                ScheduleState(); await Task.Delay(500);
                await Capture($"results-{count}-{language}");
                _apps.CloseProgress(); ScheduleState();
            }
            File.WriteAllText(Path.Combine(folder, "completed.txt"), "Synthetic, command-free WebView2 captures from the published Debug executable.");
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(folder, "error.txt"), ex.ToString());
            WriteWebLog("Progress QA failed: " + ex);
        }

        async Task Capture(string name)
        {
            using var stream = File.Create(Path.Combine(folder, name + ".png"));
            await Browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
            var layout = await Browser.CoreWebView2.ExecuteScriptAsync("JSON.stringify({cards:document.querySelectorAll('.ud-list .ud-row').length,rings:document.querySelectorAll('.ud-identity').length,status:document.querySelector('.ud-status strong')?.textContent,footerButtons:document.querySelectorAll('.ud-actions button').length,results:document.querySelectorAll('.ud-body>.ud-list .ud-row').length})");
            File.WriteAllText(Path.Combine(folder, name + ".json"), layout);
        }
    }
#endif

    private async Task RunAttentionQaAsync()
    {
        if (_visualQaStarted) return;
        _visualQaStarted = true;
        var root = @"C:\Uninstaller\reports\VM_UNINSTALL_FIX";
        Directory.CreateDirectory(root);
        try
        {
            for (var attempt = 0; attempt < 100 && !_apps.NeedsQueueReview; attempt++) await Task.Delay(100);
            ScheduleState(); await Task.Delay(500);
            var layouts = new List<object>();
            var originalLanguage = _main.LanguageCode;
            foreach (var size in new[] { (1920, 1080), (1366, 768), (1280, 800) })
            foreach (var language in new[] { "en", "ar" })
            {
                Width = size.Item1; Height = size.Item2; Left = 0; Top = 0;
                _main.LanguageCode = language; ScheduleState(); await Task.Delay(250);
                var visible = await Browser.CoreWebView2.ExecuteScriptAsync("(() => {let b=document.querySelector('[data-testid=queue-review-stop]');if(!b)return false;let r=b.getBoundingClientRect();return r.top>=0&&r.bottom<=innerHeight&&b.contains(document.elementFromPoint(r.left+r.width/2,r.top+r.height/2));})()");
                layouts.Add(new { language, width = size.Item1, height = size.Item2, stopButtonVisible = visible == "true" });
                using var capture = File.Create(Path.Combine(root, $"attention-{language}-{size.Item1}x{size.Item2}.png"));
                await Browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, capture);
                if (visible != "true") throw new InvalidOperationException($"The review/stop button is obscured at {size} / {language}.");
            }
            File.WriteAllText(Path.Combine(root, "attention-layouts.json"), JsonSerializer.Serialize(layouts, QaReportOptions));
            _main.LanguageCode = originalLanguage; ScheduleState(); await Task.Delay(150);
            using (var image = File.Create(Path.Combine(root, "attention-before-stop.png")))
                await Browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, image);
            var clicked = await Browser.CoreWebView2.ExecuteScriptAsync("(() => { const button=document.querySelector('[data-testid=queue-review-stop]'); if (!button) return false; button.click(); return true; })()");
            if (clicked != "true") throw new InvalidOperationException("The rendered review/stop button was missing.");
            for (var attempt = 0; attempt < 100 && _apps.IsBatchRunning; attempt++) await Task.Delay(100);
            if (_apps.IsBatchRunning || _apps.IsProgressOpen || _apps.BatchSkipped != 2 || _apps.BatchSuccessful != 0)
                throw new InvalidOperationException($"Review stop did not complete: running={_apps.IsBatchRunning}, open={_apps.IsProgressOpen}, skipped={_apps.BatchSkipped}.");
            await Task.Delay(350);
            using (var image = File.Create(Path.Combine(root, "attention-after-stop.png")))
                await Browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, image);
            File.WriteAllText(Path.Combine(root, "webview-stop-test.json"), JsonSerializer.Serialize(new
            { passed = true, scope = "Isolated command-free UI fixture; no uninstaller launched", _apps.IsBatchRunning,
                _apps.IsProgressOpen, _apps.BatchSkipped, _apps.BatchSuccessful, stopRequested = _apps.StopBatchAfterCurrent }, QaReportOptions));
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(root, "webview-stop-test.json"), JsonSerializer.Serialize(new { passed = false, error = ex.ToString() }));
        }
    }
}
