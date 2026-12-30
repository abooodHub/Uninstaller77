using System.IO;
using WinUninstaller.Models;
using WinUninstaller.Services;

namespace WinUninstaller.ViewModels;

public partial class AppListViewModel
{
    public sealed record ResidualReviewGroup(InstalledApp App, int RecordId, ResidualScanResult Scan,
        int Offset, IReadOnlyList<ResidualItem> Items);

    private IReadOnlyList<ResidualReviewGroup> _reviewGroups = [];
    public IReadOnlyList<ResidualReviewGroup> ResidualReviewGroups
    {
        get => _reviewGroups;
        private set
        {
            if (SetProperty(ref _reviewGroups, value)) OnPropertyChanged(nameof(NativeResidualGroups));
        }
    }
    public sealed record NativeResidualGroup(string Name, string Status, string Error, IReadOnlyList<ResidualItem> Items);
    public IEnumerable<NativeResidualGroup> NativeResidualGroups => ResidualReviewGroups.Select(group =>
        new NativeResidualGroup(group.App.Name, group.Scan.Message(LanguageCode), group.Scan.Error, group.Items));

    internal Dictionary<string, int> ResidualDeletedByApp { get; } = new(StringComparer.Ordinal);
    private CancellationTokenSource? _residualDeleteStop;
    private CancellationTokenSource? _historyScanStop;
    private CancellationTokenSource? _queueScanStop;

    private Action<int> SnapshotProgress(CancellationToken token)
    {
        var progress = new DispatcherProgress<int>(_dispatcher, value =>
        {
            if (!token.IsCancellationRequested && ResidualState == ResidualScanState.Scanning)
                ResidualScanStage = (LanguageCode == "ar" ? "تجهيز ملفات المراجعة" : "Preparing files for review") + $" ({value})";
        });
        return ((IProgress<int>)progress).Report;
    }
    internal string? HistoryScanId { get; private set; }
    internal bool HistoryScanStopping => _historyScanStop?.IsCancellationRequested == true;

    internal void CancelHistoryScan(string id)
    {
        if (HistoryScanId != id || _historyScanStop is null)
            throw new InvalidOperationException(UiStrings.Get(LanguageCode, "residualSelectionChanged"));
        _historyScanStop.Cancel();
        OnPropertyChanged(nameof(HistoryScanStopping));
    }
    private string? _reviewId;
    internal string? ResidualReviewId
    {
        get => _reviewId;
        private set
        {
            _reviewId = value;
            OnPropertyChanged(nameof(IsGroupedResidualReview));
            OnPropertyChanged(nameof(MoveToQuarantineLabel));
            OnPropertyChanged(nameof(QuarantineNoticeLabel));
        }
    }
    public bool IsGroupedResidualReview => ResidualReviewId is not null;
    internal int ResidualSelectionVersion { get; private set; }
    private IReadOnlyList<InstalledApp> _residualReviewQueue = [];

    internal async Task ReviewBrokenRegistrationAsync(string appId)
    {
        RequireMaintenanceIdle();
        if (IsResidualOpen || GetInventorySnapshot().SingleOrDefault(app => app.Id == appId) is not { } app)
            throw new InvalidDataException(UiStrings.Get(LanguageCode, "residualSelectionChanged"));
        using var lease = _journal.AcquireExecutionLease();
        if (QueueJournal.NeedsReview(_journal.Read())) throw new InvalidOperationException("UnregisteredApp:OperationBusy");
        IsCleaningResiduals = true;
        try
        {
            var evidence = await Task.Run(() => BrokenRegistrationReview.Capture(app))
                ?? throw new InvalidDataException(UiStrings.Get(LanguageCode, "residualSelectionChanged"));
            var item = new ResidualItem
            {
                Type = ResidualType.RegistryKey, Path = evidence.Path, CanClean = true, BrokenRegistration = evidence,
                Confidence = ConfidenceLevel.High, EvidenceClass = ResidualEvidenceClass.Confirmed,
                Reason = UiStrings.Get(LanguageCode, "forcedRegistrationEvidence") + " " + evidence.MissingRoot
            };
            var scan = new ResidualScanResult(ResidualScanState.CompletedWithFindings, [item],
                UiStrings.Get(LanguageCode, "forcedRegistrationEvidence"), ScannedLocations: 2,
                InstallFolder: ResidualInstallFolderState.Missing);
            ResidualReviewGroups = [new(app, 0, scan, 0, [item])];
            ResidualDeletedByApp.Clear();
            ResidualDeletionAttempted = false;
            LastResidualDeletedCount = LastResidualKeptCount = LastResidualSkippedCount = LastResidualFailedCount = 0;
            LastResidualDeletedRegistryCount = 0;
            LastResidualDeletedFileBytes = LastResidualDeletedBytes = 0;
            _residualReviewQueue = [app];
            ResidualState = scan.State;
            ResidualScannedLocations = scan.ScannedLocations;
            OpenQueueResidualReviewAfterScan();
        }
        finally { IsCleaningResiduals = false; }
    }

    internal async Task RescanHistoryResidualsAsync(int recordId, bool deep)
    {
        RequireMaintenanceIdle();
        if (IsResidualOpen || recordId <= 0) throw new InvalidDataException(UiStrings.Get(LanguageCode, "residualSelectionChanged"));
        using var lease = _journal.AcquireExecutionLease();
        if (QueueJournal.NeedsReview(_journal.Read())) throw new InvalidOperationException("UnregisteredApp:OperationBusy");
        var record = _db.GetRecord(recordId);
        if (record is null || !ResidualHistoryIdentity.TryRestore(record, out var app, checkRegistration: false) || app is null)
            throw new InvalidDataException(UiStrings.Get(LanguageCode, "residualHistoryRescanUnavailable"));
        using var stop = new CancellationTokenSource();
        _historyScanStop = stop;
        HistoryScanId = Guid.NewGuid().ToString("N");
        IsCleaningResiduals = true;
        try
        {
            ResidualState = ResidualScanState.Scanning;
            ResidualScannedLocations = 0;
            ResidualScanStage = UiStrings.Get(LanguageCode, "residualScanScanning");
            var scan = await RunHistoryScanAsync(_db, recordId, RequireAbsent, token => _residualScanner.ScanResidualsAsync(app,
                new DispatcherProgress<ResidualScanService.ScanProgress>(_dispatcher, value =>
                {
                    if (_historyScanStop != stop || stop.IsCancellationRequested) return;
                    ResidualScanStage = LocalizeResidualStage(value.Stage); ResidualScannedLocations = value.ScannedLocations;
                }), deep, token), UiStrings.Get(LanguageCode, "residualScanCancelled"), stop.Token);
            ResidualState = scan.State;
            if (!scan.Completed)
            {
                SetWebNotice(scan.Error.Length == 0 ? scan.Message(LanguageCode) : scan.Error, scan.State == ResidualScanState.Failed);
                return;
            }
            ResidualState = ResidualScanState.Scanning;
            var report = SnapshotProgress(stop.Token);
            var items = await ResidualScanService.PreparePermanentReviewAsync(app, scan, [app], reportProgress: report, stop: stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            ResidualState = scan.State;
            ResidualReviewGroups = [new ResidualReviewGroup(app, recordId, scan, 0, items)];
            ResidualDeletedByApp.Clear();
            _residualReviewQueue = [app];
            ResidualDeletionAttempted = false;
            LastResidualDeletedCount = 0;
            LastResidualKeptCount = 0;
            LastResidualSkippedCount = 0;
            LastResidualFailedCount = 0;
            LastResidualDeletedBytes = 0;
            LastResidualDeletedRegistryCount = 0;
            LastResidualDeletedFileBytes = 0;
            ResidualItems = new(items);
            foreach (var item in ResidualItems) { item.IsSelected = false; item.PropertyChanged += ResidualItemChanged; }
            ResidualState = scan.State;
            ResidualScannedLocations = scan.ScannedLocations;
            ResidualReviewId = Guid.NewGuid().ToString("N");
            ResidualSelectionVersion = 0;
            IsResidualOpen = true;
            OnPropertyChanged(nameof(TotalResidualSizeBytes));
            OnPropertyChanged(nameof(TotalResidualSizeDisplay));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            ResidualState = ResidualScanState.Cancelled;
            _db.UpdateResidualScanStatus(recordId, "ResidualScan:Cancelled");
        }
        finally { _historyScanStop = null; HistoryScanId = null; IsCleaningResiduals = false; }

        async Task RequireAbsent(CancellationToken token)
        {
            if (app.Source == "MSIX")
            {
                var observation = await MsixDeploymentService.QueryAsync(app.Id, cancellation: token);
                if (observation.Verification == VerificationStatus.VerifiedRemoved) return;
                throw new InvalidDataException(UiStrings.Get(LanguageCode, "residualHistoryRescanChanged") + " " + observation.Error);
            }
            var registry = UninstallRegistration.ReadExpected(app);
            if (registry.State != UninstallRegistration.Presence.Absent)
                throw new InvalidDataException(UiStrings.Get(LanguageCode, "residualHistoryRescanChanged") + " " + registry.Error);
        }
    }

    internal static async Task<ResidualScanResult> RunHistoryScanAsync(DatabaseService db, int recordId,
        Func<CancellationToken, Task> requireAbsent, Func<CancellationToken, Task<ResidualScanResult>> scan,
        string cancellationReason, CancellationToken token)
    {
        db.UpdateResidualScanStatus(recordId, "ResidualScan:Scanning");
        ResidualScanResult result;
        try
        {
            token.ThrowIfCancellationRequested();
            await requireAbsent(token);
            token.ThrowIfCancellationRequested();
            result = await scan(token);
            token.ThrowIfCancellationRequested();
            if (result.Completed) await requireAbsent(token);
            token.ThrowIfCancellationRequested();
            if (result.State == ResidualScanState.Cancelled) result = result with { Items = [], Error = cancellationReason };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { result = new(ResidualScanState.Cancelled, [], cancellationReason); }
        catch (Exception ex)
        { result = new(ResidualScanState.Failed, [], $"{ex.GetType().Name}: {ex.Message}"); }
        db.UpdateResidualScanStatus(recordId, result.StorageStatus, result.Error);
        return result;
    }

    internal void SelectResidualGroup(string reviewId, string appId, bool selected, string? kind = null)
    {
        RequireOpenResidualReview(reviewId);
        var group = ResidualReviewGroups.SingleOrDefault(group => group.App.Id == appId)
            ?? throw new InvalidDataException(UiStrings.Get(LanguageCode, "residualSelectionChanged"));
        foreach (var item in group.Items.Where(item => item.CanClean && item.CanSelectInBulk && (kind switch
        {
            "files" => item.Type is ResidualType.File or ResidualType.Directory,
            "registry" => item.Type is ResidualType.RegistryKey or ResidualType.RegistryValue,
            "system" => item.Type is not (ResidualType.File or ResidualType.Directory or ResidualType.RegistryKey or ResidualType.RegistryValue),
            null => true,
            _ => false
        }))) item.IsSelected = selected;
    }

#if DEBUG
    public void ShowSyntheticResidualReviewPreview()
    {
        var apps = new[]
        {
            new InstalledApp { Id = "ResidualPreview_Dropbox", Name = "Dropbox", IconImage = IconExtractionService.GenerateAppAvatar("Dropbox", 64) },
            new InstalledApp { Id = "ResidualPreview_Editor", Name = "Preview Editor", IconImage = IconExtractionService.GenerateAppAvatar("Preview Editor", 64) },
            new InstalledApp { Id = "ResidualPreview_Notes", Name = "Preview Notes", IconImage = IconExtractionService.GenerateAppAvatar("Preview Notes", 64) }
        };
        var counts = new[] { 64, 7, 5 };
        var groups = new List<ResidualReviewGroup>();
        var offset = 0;
        for (var groupIndex = 0; groupIndex < apps.Length; groupIndex++)
        {
            var app = apps[groupIndex];
            var groupItems = Enumerable.Range(0, counts[groupIndex]).Select(i => new ResidualItem
            {
                Path = $@"C:\Users\Preview\AppData\Local\{app.Name}\Data\cache\very-long-folder-name\residual-file-{i + 1:000}.bin",
                SizeBytes = (i + 1) * 4096L,
                Type = ResidualType.File,
                CanClean = i % 9 != 0,
                IsSelected = false
            }).ToArray();
            var scan = new ResidualScanResult(ResidualScanState.CompletedWithFindings, groupItems);
            groups.Add(new ResidualReviewGroup(app, -1, scan, offset, groupItems));
            offset += groupItems.Length;
        }
        ResidualReviewGroups = groups;
        ResidualItems = new(groups.SelectMany(group => group.Items));
        ResidualReviewId = Guid.NewGuid().ToString("N");
        ResidualSelectionVersion = 0;
        IsResidualOpen = true;
        IsBatchRunning = false;
        OnPropertyChanged(nameof(TotalResidualSizeBytes));
        OnPropertyChanged(nameof(TotalResidualSizeDisplay));
    }
#endif

    private async Task ReviewQueueResidualsAsync(IReadOnlyList<InstalledApp> queue, List<(InstalledApp App, int RecordId)> verified,
        Dictionary<string, DesktopShortcutCleanupService.Snapshot> shortcutSnapshots,
        Dictionary<string, RegistryResidualEvidence> registryEvidence, bool deep)
    {
        using var stop = new CancellationTokenSource();
        _queueScanStop = stop;
        var report = SnapshotProgress(stop.Token);
        var terminalState = OperationState;
        var terminalApp = ProgressApp;
        OperationState = UninstallOperationState.ScanningResiduals;
        ResidualState = ResidualScanState.Scanning;
        ResidualScannedLocations = 0;
        ResidualScanStage = "";
        try
        {
            var groups = new List<ResidualReviewGroup>();
            var offset = 0;
            var records = verified.ToLookup(entry => entry.App.Id, StringComparer.Ordinal);
            var targets = queue.Where(app => records.Contains(app.Id)).ToArray();
            var scans = new ResidualScanResult[targets.Length];
            var measured = new int[targets.Length];
            foreach (var app in targets) SaveResidualHistory(records[app.Id].First().RecordId, "ResidualScan:Scanning", 0, 0, "");
            await Parallel.ForAsync(0, targets.Length, new ParallelOptions
            {
                CancellationToken = stop.Token,
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 2)
            }, async (index, token) =>
            {
                var app = targets[index];
                scans[index] = await ObserveQueueScanAsync(() => _residualScanner.ScanResidualsAsync(app,
                    new DispatcherProgress<ResidualScanService.ScanProgress>(_dispatcher, value =>
                    {
                        if (ResidualState != ResidualScanState.Scanning || value.ScannedLocations < measured[index]) return;
                        ProgressApp = app;
                        ResidualScanStage = LocalizeResidualStage(value.Stage);
                        ResidualScannedLocations += value.ScannedLocations - measured[index];
                        measured[index] = value.ScannedLocations;
                    }), deep, token), deep);
            });
            // Share a point-in-time inventory only when presenting the preview.
            // Clean() independently rediscovers owners immediately before every registry mutation.
            var owners = registryEvidence.Count == 0 ? null : await Task.Run(RegistryResidualCleanupService.ReadOwnershipInventory);
            for (var index = 0; index < targets.Length; index++)
            {
                var app = targets[index];
                var recordId = records[app.Id].First().RecordId;
                var scan = scans[index];
                SaveResidualHistory(recordId, scan.StorageStatus, 0, 0, scan.Error);
                shortcutSnapshots.TryGetValue(app.Id, out var shortcutSnapshot);
                registryEvidence.TryGetValue(app.Id, out var registrySnapshot);
                var items = await ResidualScanService.PreparePermanentReviewAsync(app, scan, queue, shortcutSnapshot, registrySnapshot, owners, report, stop.Token);
                groups.Add(new(app, recordId, scan, offset, items));
                offset += items.Count;
            }

            ResidualDeletedByApp.Clear();
            ResidualScannedLocations = scans.Sum(scan => scan.ScannedLocations);
            ResidualState = groups.Any(group => group.Scan.State == ResidualScanState.Failed) ? ResidualScanState.Failed
                : groups.Any(group => group.Scan.State == ResidualScanState.Cancelled) ? ResidualScanState.Cancelled
                : offset > 0 ? ResidualScanState.CompletedWithFindings
                : groups.Any(group => group.Scan.Completed) ? ResidualScanState.CompletedNoFindings : ResidualScanState.NotScanned;
            // Review verified removals even when their scan has no findings.
            // Programs still installed belong in the queue results, not residual review.
            PublishScannedGroups(queue, groups);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            ResidualState = ResidualScanState.Cancelled;
            foreach (var entry in verified) SaveResidualHistory(entry.RecordId, "ResidualScan:Cancelled", 0, 0, "");
        }
        finally { _queueScanStop = null; ProgressApp = terminalApp; OperationState = terminalState; }
    }

    internal void PublishScannedGroups(IReadOnlyList<InstalledApp> queue, IReadOnlyList<ResidualReviewGroup> groups)
    {
        CloseQueueResidualReview();
        ResidualReviewGroups = groups;
        _residualReviewQueue = queue;
        if (groups.Count > 0) OpenQueueResidualReviewAfterScan();
    }

    internal static async Task<ResidualScanResult> ObserveQueueScanAsync(Func<Task<ResidualScanResult>> scan, bool deep)
    {
        try { return await scan() ?? new(ResidualScanState.Failed, [], "Scanner returned no result.", Deep: deep); }
        catch (OperationCanceledException ex) { return new(ResidualScanState.Cancelled, [], ex.Message, Deep: deep); }
        catch (Exception ex) { return new(ResidualScanState.Failed, [], ex.Message, Deep: deep); }
    }

    internal void RequireOpenResidualReview(string reviewId)
    {
        if (!IsResidualOpen || IsBatchRunning || IsCleaningResiduals || ResidualReviewId != reviewId)
            throw new InvalidDataException(UiStrings.Get(LanguageCode, "residualSelectionChanged"));
    }

    internal void OpenQueueResidualReview()
    {
        if (IsBatchRunning || IsCleaningResiduals || IsResidualOpen ||
            ResidualReviewGroups.Count == 0)
            throw new InvalidDataException(UiStrings.Get(LanguageCode, "residualSelectionChanged"));
        OpenQueueResidualReviewAfterScan();
    }

    private void OpenQueueResidualReviewAfterScan()
    {
        ResidualReviewId = Guid.NewGuid().ToString("N");
        ResidualSelectionVersion = 0;
        ResidualItems = new(ResidualReviewGroups.SelectMany(group => group.Items));
        foreach (var item in ResidualItems)
        {
            item.IsSelected = false;
            item.PropertyChanged += ResidualItemChanged;
        }
        IsResidualOpen = true;
        OnPropertyChanged(nameof(TotalResidualSizeBytes));
        OnPropertyChanged(nameof(TotalResidualSizeDisplay));
    }

    internal void RequireCurrentResidualReview(string reviewId, int selectionVersion, bool confirmed)
    {
        RequireOpenResidualReview(reviewId);
        if (!confirmed || ResidualSelectionVersion != selectionVersion || !ResidualItems.Any(item => item.CanClean && item.IsSelected))
            throw new InvalidDataException(UiStrings.Get(LanguageCode, "residualSelectionChanged"));
    }

    internal async Task DeleteQueueResidualsAsync(string reviewId, int selectionVersion)
    {
        RequireCurrentResidualReview(reviewId, selectionVersion, true);
        RequireUnregisteredIdle();
        using var lease = _journal.AcquireExecutionLease();
        if (QueueJournal.NeedsReview(_journal.Read())) throw new InvalidOperationException("UnregisteredApp:OperationBusy");
        ResidualDeleteTotalCount = ResidualItems.Count(item => item.CanClean && item.IsSelected);
        ResidualDeleteProcessedCount = 0;
        LastResidualSkippedCount = 0;
        LastResidualFailedCount = 0;
        LastResidualDeletedRegistryCount = 0;
        LastResidualDeletedFileBytes = 0;
        ResidualDeletionAttempted = true;
        ResidualDeleteStopRequested = false;
        using var stop = new CancellationTokenSource();
        _residualDeleteStop = stop;
        IsCleaningResiduals = true;
        try
        {
            var historySaved = true;
            var deleted = 0;
            var kept = 0;
            long deletedBytes = 0;
            var refreshInventory = false;
            var deletedItems = new HashSet<ResidualItem>();
            foreach (var group in ResidualReviewGroups)
            {
                if (stop.IsCancellationRequested) break;
                var selected = group.Items.Where(item => item.CanClean && item.IsSelected).ToArray();
                if (selected.Length == 0) continue;
                ResidualDeleteCurrentApp = group.App.Name;
                var previouslyProcessed = ResidualDeleteProcessedCount;
                var progress = new DispatcherProgress<(int Processed, string Path)>(_dispatcher, update =>
                {
                    if (_residualDeleteStop != stop || ResidualDeleteProcessedCount > previouslyProcessed + update.Processed) return;
                    ResidualDeleteProcessedCount = previouslyProcessed + update.Processed;
                    ResidualDeleteCurrentPath = update.Path;
                });
                ResidualScanService.PermanentResult result;
                if (selected is [{ BrokenRegistration: { } evidence } item])
                {
                    var (disposition, backup) = await Task.Run(() => BrokenRegistrationReview.Remove(group.App, evidence, _db.DataDirectory, stop.Token));
                    var removed = disposition == ResidualScanService.PermanentDisposition.Deleted;
                    result = new(removed ? 1 : 0, 0, removed ? [] : [item], [new(item, disposition, backup)]);
                    try { _db.AddRecord(new UninstallRecord
                    {
                        AppId = group.App.Id, AppName = group.App.Name, Publisher = group.App.Publisher, Version = group.App.Version,
                        UninstallDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
                        Outcome = removed ? "ForcedRegistration" : "Failed", Success = removed, ExitObserved = false,
                        Notes = $"Forced registration review: {disposition}.\nRegistry: {evidence.Path}\nMissing folder: {evidence.MissingRoot}\nBackup: {backup}"
                    }); }
                    catch (Exception ex) { ProgressLogs.Add(ex.Message); }
                    refreshInventory |= removed;
                }
                else result = await ResidualScanService.DeleteReviewedFilesAsync(group.App, _residualReviewQueue, selected,
                    progress: progress, stop: stop.Token);
                deleted += result.Deleted;
                ResidualDeletedByApp[group.App.Id] = ResidualDeletedByApp.GetValueOrDefault(group.App.Id) + result.Deleted;
                kept += result.Kept.Count;
                deletedBytes += result.Bytes;
                LastResidualSkippedCount += result.Attempts.Count(attempt => attempt.Disposition is
                    ResidualScanService.PermanentDisposition.Retained or ResidualScanService.PermanentDisposition.Changed);
                LastResidualFailedCount += result.Attempts.Count(attempt => attempt.Disposition ==
                    ResidualScanService.PermanentDisposition.Inaccessible);
                ResidualDeleteProcessedCount = previouslyProcessed + result.Attempts.Count;
                foreach (var attempt in result.Attempts.Where(attempt => attempt.Disposition == ResidualScanService.PermanentDisposition.Deleted))
                {
                    deletedItems.Add(attempt.Item);
                    if (attempt.Item.Type is ResidualType.RegistryKey or ResidualType.RegistryValue)
                        LastResidualDeletedRegistryCount++;
                    else if (attempt.Item.Type is ResidualType.File or ResidualType.Shortcut)
                        LastResidualDeletedFileBytes += attempt.Item.SizeBytes;
                }
                if (group.RecordId > 0) historySaved &= SaveResidualHistory(group.RecordId, "ResidualPermanent:" + group.Scan.State, result.Deleted, result.Bytes,
                    $"Permanent residual deletion: {result.Deleted} deleted, {result.Kept.Count} kept.\n" +
                    string.Join("\n", result.Attempts.Select(attempt =>
                        $"{attempt.Disposition}: {attempt.Item.Path}" + (attempt.BackupPath is null ? "" : $"; backup: {attempt.BackupPath}"))));
            }
            if (refreshInventory) await LoadAppsAsync();
            LastResidualDeletedCount = deleted;
            LastResidualKeptCount = kept;
            LastResidualDeletedBytes = deletedBytes;
            LastResidualSkippedCount += ResidualDeleteTotalCount - ResidualDeleteProcessedCount;
            CloseQueueResidualReview();
            var offset = 0;
            ResidualReviewGroups = ResidualReviewGroups.Select(group =>
            {
                var remaining = group.Items.Where(item => !deletedItems.Contains(item)).ToArray();
                var updated = group with { Offset = offset, Items = remaining };
                offset += remaining.Length;
                return updated;
            }).ToArray();
            if (!historySaved) SetWebNotice(UiStrings.Get(LanguageCode, "residualHistoryFailed"), true);
            else SetWebNotice(string.Format(System.Globalization.CultureInfo.CurrentCulture,
                UiStrings.Get(LanguageCode, "residualPermanentResult"), deleted, kept,
                LastResidualSkippedCount, LastResidualFailedCount), kept > 0);
        }
        finally
        {
            _residualDeleteStop = null;
            IsCleaningResiduals = false;
            ResidualDeleteCurrentApp = "";
            ResidualDeleteCurrentPath = "";
            ResidualDeleteStopRequested = false;
        }
    }

    internal void StopResidualCleanup(string reviewId)
    {
        if (_residualDeleteStop is not { } stop || !IsCleaningResiduals || ResidualReviewId != reviewId)
            throw new InvalidDataException(UiStrings.Get(LanguageCode, "residualSelectionChanged"));
        stop.Cancel();
        ResidualDeleteStopRequested = true;
    }

    private bool SaveResidualHistory(int recordId, string status, int count, long bytes, string detail)
    {
        try
        {
            if (status.StartsWith("ResidualPermanent:", StringComparison.Ordinal))
                _db.AddResidualCleanupResult(recordId, status, count, bytes, detail);
            else _db.UpdateResidualScanStatus(recordId, status, detail);
            return true;
        }
        catch (Exception ex)
        {
            ProgressLogs.Add(ex.Message);
            SetWebNotice(UiStrings.Get(LanguageCode, "residualHistoryFailed"), true);
            return false;
        }
    }

    private void CloseQueueResidualReview()
    {
        IsResidualOpen = false;
        foreach (var item in ResidualItems) item.PropertyChanged -= ResidualItemChanged;
        ResidualItems.Clear();
        ResidualReviewId = null;
    }
}
