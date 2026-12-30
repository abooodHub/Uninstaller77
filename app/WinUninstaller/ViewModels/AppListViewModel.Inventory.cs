using System.Diagnostics;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using WinUninstaller.Services;

namespace WinUninstaller.ViewModels;

public partial class AppListViewModel
{
    [ObservableProperty] private string _inventoryState = "NotStarted";
    [ObservableProperty] private string _inventoryStage = "Preparing List";
    [ObservableProperty] private string _inventoryError = "";
    [ObservableProperty] private long _inventoryRevision;
    private long _scanGeneration;
    private Stopwatch? _inventoryClock;
    private long _discoveryMs, _iconsMs;
    private IReadOnlyList<RegistryDiscoveryService.DiscoveryDiagnostic> _inventoryDiagnostics = Array.Empty<RegistryDiscoveryService.DiscoveryDiagnostic>();
    public IReadOnlyList<RegistryDiscoveryService.DiscoveryDiagnostic> DiscoveryDiagnostics => _inventoryDiagnostics;
    private readonly CsvExportService.InventoryStamp _exportStamp = new();
    internal bool CanExportCurrentInventory => _exportStamp.CanExport(InventoryState, IsLoading);
    internal string InventoryExportNotice => string.Format(System.Globalization.CultureInfo.CurrentCulture,
        UiStrings.Get(LanguageCode, "inventoryExportBlocked"),
        _exportStamp.LastComplete?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", System.Globalization.CultureInfo.InvariantCulture)
            ?? UiStrings.Get(LanguageCode, "inventoryNeverCompleted"));
    public bool HasConfirmedInventory { get; private set; }

    private async Task LoadInventoryAsync()
    {
        if (_disposed || IsBatchRunning) return;
        var generation = Interlocked.Increment(ref _scanGeneration);
        _loadCts?.Cancel();
        var owner = _loadCts = new();
        var token = owner.Token;
        var iconsOwnSource = false;
        IsLoading = true; InventoryState = "Loading"; InventoryError = "";
        InventoryStage = "Reading Registry";
        _inventoryClock = Stopwatch.StartNew();
        var clock = _inventoryClock;
        // Keep diagnostics, configuration and test doubles on the same
        // discovery boundary used by the rest of the view model.
        var discovery = _registry;
        try
        {
            var progress = new DispatcherProgress<string>(_dispatcher, stage =>
            { if (generation == _scanGeneration) InventoryStage = stage; });
            var (apps, diagnostics) = await Task.Run(() =>
            {
                var (discovered, observedSources) = discovery.DiscoverSnapshot(true, progress, token);
                try { InstallationLogs.MarkLoggedApps(discovered, token); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                { Debug.WriteLine("Installation logs unavailable: " + ex.Message); }
                return (discovered, observedSources);
            }, token);
            token.ThrowIfCancellationRequested();
            if (generation != _scanGeneration) return;
            _discoveryMs = clock.ElapsedMilliseconds;
            _inventoryDiagnostics = diagnostics;
            var incomplete = _inventoryDiagnostics.Where(source => source.Errors > 0 || source.SourceErrors > 0 || source.Cancelled || source.TimedOut).ToArray();
            if (apps.Count == 0 && _inventoryDiagnostics.Count == incomplete.Length)
                throw new InvalidOperationException("All application discovery sources failed. See discovery diagnostics.");
            apps = InventoryIntegrity.CurrentRegistrations(apps);
            _allApps = apps; ObserveSelection(apps); ApplyFilterAndSort(); UpdateCounts();
            _exportStamp.Observe(incomplete.Length == 0, DateTimeOffset.UtcNow);
            HasConfirmedInventory = true; InventoryRevision = generation;
            InventoryError = string.Join(" · ", incomplete.Select(source => source.Source));
            InventoryState = incomplete.Length > 0 ? "Partial" : apps.Count == 0 ? "Empty" : "Loaded";
            StatusText = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                UiStrings.Get(LanguageCode, "foundAppsStatus"), apps.Count, RecentCount, LargeCount, StoreCount);
            OnPropertyChanged(nameof(HasConfirmedInventory)); OnPropertyChanged(nameof(DiscoveryDiagnostics));
            WriteInventoryTiming("ListReady", generation, clock.ElapsedMilliseconds);
            IsLoading = false;
            iconsOwnSource = true;
            _ = FinishIconsAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (generation != _scanGeneration) return;
            InventoryState = "Failed"; InventoryError = ex.Message;
            OnPropertyChanged(nameof(DiscoveryDiagnostics));
            StatusText = UiStrings.Get(LanguageCode, "discoveryError") + ": " + ex.Message;
        }
        finally
        {
            if (!iconsOwnSource) ReleaseSource();
            if (generation == _scanGeneration) IsLoading = false;
        }

        async Task FinishIconsAsync()
        {
            try { await LoadMeasuredIconsAsync(generation, token); }
            catch (Exception ex) { Debug.WriteLine("Icon loading failed: " + ex.Message); }
            finally { ReleaseSource(); }
        }
        void ReleaseSource()
        {
            if (ReferenceEquals(_loadCts, owner)) _loadCts = null;
            owner.Dispose();
        }
    }

    private async Task LoadMeasuredIconsAsync(long generation, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        await LoadIconsInBackgroundAsync(token);
        if (generation != _scanGeneration || token.IsCancellationRequested) return;
        _iconsMs = clock.ElapsedMilliseconds;
        WriteInventoryTiming("IconsReady", generation, _inventoryClock?.ElapsedMilliseconds ?? 0);
    }

    public void RecordInventoryRendered(long revision, int durationMs)
    {
        if (revision != InventoryRevision || !HasConfirmedInventory) return;
        WriteInventoryTiming("Rendered", revision, _inventoryClock?.ElapsedMilliseconds ?? 0, durationMs);
    }

    private void WriteInventoryTiming(string stage, long generation, long elapsedMs, int? renderMs = null)
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinUninstaller", "Logs");
        try
        {
            Directory.CreateDirectory(folder);
            File.AppendAllText(Path.Combine(folder, "inventory-timing.jsonl"), JsonSerializer.Serialize(new
            { time = DateTimeOffset.Now, generation, stage, elapsedMs, discoveryMs = _discoveryMs, iconsMs = _iconsMs,
                renderMs, sources = _inventoryDiagnostics, pid = Environment.ProcessId }) + Environment.NewLine);
        }
        catch (Exception ex) { Debug.WriteLine("Inventory timing log unavailable: " + ex.Message); }
    }
}
