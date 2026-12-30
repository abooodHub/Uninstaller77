using System.Collections.ObjectModel;
using System.IO;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinUninstaller.Models;
using WinUninstaller.Services;

namespace WinUninstaller.ViewModels;

public partial class AppListViewModel
{
    private const string CriticalQueueFailureAction = "CriticalQueueFailure";
    private readonly QueueJournal _journal;
    private readonly QueueProtectionService _queueProtection;
    [ObservableProperty] private bool _protectBeforeUninstall;
    [ObservableProperty] private bool _preparingProtection;
    internal QueueProtectionReport? ProtectionReport { get; private set; }
    public bool CanOpenSystemRestore => ProtectionReport?.Restore.Status == "Succeeded" && IsBatchQueue && !IsBatchRunning && !NeedsQueueReview;
    public string OpenSystemRestoreLabel => UiStrings.Get(LanguageCode, "protectionOpenSystemRestore");
    public string ProtectionWarning => ProtectionReport?.HasFailure == true
        ? string.Join(" · ", UiStrings.Get(LanguageCode, "protectionWarning"), ProtectionReport.RestoreText(LanguageCode), ProtectionReport.RegistryText(LanguageCode)) : "";
    private TaskCompletionSource<string>? _restoreChoice;
    internal string? RestorePromptId { get; private set; }

    private async Task<string> AskRestoreDecisionAsync(QueueProtectionReport report)
    {
        ProtectionReport = report;
        OnPropertyChanged(nameof(ProtectionWarning));
        if (!UseWebUi)
        {
            if (report.RestoreUnresolved)
                return System.Windows.MessageBox.Show(report.RestoreText(LanguageCode) + Environment.NewLine +
                    UiStrings.Get(LanguageCode, "protectionRecheck"), "Uninstaller 77", System.Windows.MessageBoxButton.OKCancel,
                    System.Windows.MessageBoxImage.Warning, System.Windows.MessageBoxResult.Cancel) == System.Windows.MessageBoxResult.OK ? "Retry" : "Cancel";
            var result = System.Windows.MessageBox.Show(report.RestoreText(LanguageCode) + Environment.NewLine +
                UiStrings.Get(LanguageCode, "protectionChoiceNative"), "Uninstaller 77", System.Windows.MessageBoxButton.YesNoCancel,
                System.Windows.MessageBoxImage.Warning, System.Windows.MessageBoxResult.Cancel);
            return result switch { System.Windows.MessageBoxResult.Yes => "Retry", System.Windows.MessageBoxResult.No => "Continue", _ => "Cancel" };
        }

        var response = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _restoreChoice = response;
        RestorePromptId = Guid.NewGuid().ToString("N");
        OnPropertyChanged(nameof(RestorePromptId));
        try { return await response.Task; }
        finally
        {
            _restoreChoice = null;
            RestorePromptId = null;
            OnPropertyChanged(nameof(RestorePromptId));
        }
    }

    internal void ChooseRestoreDecision(string promptId, string choice)
    {
        if (choice is not ("Retry" or "Cancel" or "Continue") || RestorePromptId != promptId ||
            choice == "Continue" && ProtectionReport?.RestoreUnresolved == true ||
            _restoreChoice?.TrySetResult(choice) != true)
            throw new InvalidOperationException(UiStrings.Get(LanguageCode, "residualSelectionChanged"));
    }

    private QueueJournalSnapshot? _queueSnapshot;
    private QueueStopController _queueControl = new();
    private bool _closeAfterReview;
    private bool _recoveringQueue;
    private string? _restartAbsenceQueueId;
    public bool IsQueuePreview { get; private set; }
    internal bool IsInstallationRecording { get; set; }
    [ObservableProperty] private UninstallOperationState _operationState = UninstallOperationState.Idle;
    [ObservableProperty] private bool _verificationRetrying;
    [ObservableProperty] private string _attentionDetails = "";
    [ObservableProperty] private string _attentionFailureCode = "";
    [ObservableProperty] private int? _attentionExitCode;
    [ObservableProperty] private ResidualScanState _residualState = ResidualScanState.NotScanned;
    public IReadOnlyList<QueueJournalItem> QueueItems => _queueSnapshot?.Items ?? Array.Empty<QueueJournalItem>();
    public bool NeedsQueueReview => _queueSnapshot?.AcknowledgedUnresolvedAt is null && (_recoveringQueue ||
        OperationState == UninstallOperationState.NeedsUserAttention || !IsBatchRunning && QueueItems.Any(QueueReviewVerifier.IsRestartPending));
    public bool HasPendingQueueReview => !IsBatchRunning && (_recoveringQueue || QueueJournal.NeedsReview(_queueSnapshot));
    public bool CanAcknowledgeReview => !IsBatchRunning && !VerificationRetrying && _queueSnapshot is not null && NeedsQueueReview;
    internal bool CanPrepareRemaining => CanAcknowledgeReview && _restartAbsenceQueueId == ReviewQueueId && HasConfirmedInventory &&
        QueueItems.Any(item => item.StartedAt is null);
    public string ReviewQueueId => _queueSnapshot?.QueueId ?? "";
    public QueueJournalSnapshot? ReviewSnapshot => _queueSnapshot;
    public string OpenAppxLogLabel => UiStrings.Get(LanguageCode, "openAppxLog");
    public bool CanOpenLatestAppxLog => !IsBatchRunning && QueueItems.Any(HasAppxLog);
    internal static bool HasAppxLog(QueueJournalItem item) => UninstallService.IsAppx(item.App) &&
        AppxAttemptLog.ExistingPath(item.OperationId) is not null;
    [ObservableProperty] private string _reviewObservation = "";
    [ObservableProperty] private string _reviewRegistrationState = "NotChecked";
    public bool CanCancelCurrent => IsBatchRunning && !PreparingProtection && _uninstallCts is { IsCancellationRequested: false } &&
        OperationState is UninstallOperationState.Preparing or UninstallOperationState.Launching or
            UninstallOperationState.Running or UninstallOperationState.AwaitingCompletion or UninstallOperationState.WaitingForMsiRetry;
    internal int UninstallWaitSeconds { get => _uninstaller.WaitSeconds; set => _uninstaller.WaitSeconds = value; }
    public int QueueRemaining => QueueItems.Count(item => item.StartedAt is null && item.State != UninstallOperationState.Cancelled);
    partial void OnOperationStateChanged(UninstallOperationState value)
    { OnPropertyChanged(nameof(NeedsQueueReview)); OnPropertyChanged(nameof(CanCancelCurrent)); }

    internal async Task RecoverInterruptedQueueAsync()
    {
        try
        {
            var saved = _journal.ReadForRecovery();
            if (!QueueJournal.NeedsReview(saved)) return;
            var interrupted = saved!.Active || saved.InterruptionDetectedAt is not null;
            _queueSnapshot = interrupted && saved.InterruptionDetectedAt is null
                ? _journal.RecordReview(saved.QueueId, "RecoveryDetected", "Interruption detected on application startup; no operation resumed.") : saved;
            _recoveringQueue = true;
            IsQueuePreview = Environment.GetCommandLineArgs().Contains("--ui-phase11-test");
            OperationState = UninstallOperationState.NeedsUserAttention;
            BatchState = BatchQueueState.NeedsUserAttention;
            IsBatchQueue = true;
            BatchTotal = saved.Items.Count;
            BatchCompleted = saved.Items.Count(item => item.StartedAt is not null && (item.FinishedAt is not null || item.State == UninstallOperationState.NeedsUserAttention));
            BatchResults = new(saved.Items.Where(item => item.FinishedAt is not null || item.State == UninstallOperationState.NeedsUserAttention).Select(item =>
                ToBatchDisplay(new(item.App, item.State == UninstallOperationState.Completed ? BatchItemState.Succeeded
                    : item.State == UninstallOperationState.Partial ? BatchItemState.Partial
                    : item.State == UninstallOperationState.NeedsUserAttention ? BatchItemState.NeedsAttention
                    : item.State == UninstallOperationState.Failed ? BatchItemState.Failed : (item.State == UninstallOperationState.NotInstalled || QueueReviewVerifier.NeverStarted(item)) ? BatchItemState.Skipped : BatchItemState.Cancelled, item.Message, item.ExitCode, item.FailureCode))));
            ProgressTitle = "Uninstaller 77";
            var criticalFailure = saved.Reviews?.LastOrDefault(review => review.Action == CriticalQueueFailureAction);
            var corruptJournal = saved.Reviews?.LastOrDefault(review => review.Action == QueueJournal.CorruptJournalAction);
            ProgressStatus = corruptJournal is not null ? UiStrings.Get(LanguageCode, "queueCorruptRecovered")
                : criticalFailure is not null
                ? UiStrings.Get(LanguageCode, "queueCriticalError")
                : interrupted ? UiStrings.Get(LanguageCode, "queueInterrupted") : UiStrings.Get(LanguageCode, "queueNeedsAttention");
            CurrentStage = ProgressStatus;
            var restart = saved.Items.LastOrDefault(QueueReviewVerifier.IsRestartPending);
            var unresolved = restart ?? saved.Items.FirstOrDefault(QueueReviewVerifier.IsUnresolved);
            _restartAbsenceQueueId = null;
            ProgressApp = unresolved?.App
                ?? LastStartedItem(_queueSnapshot.Items)?.App
                ?? (_queueSnapshot.Items.Count > 0 ? _queueSnapshot.Items[0].App : null);
            AttentionDetails = corruptJournal?.Evidence ?? criticalFailure?.Evidence ?? UiStrings.Get(LanguageCode, "queueReviewUncertain");
            ReviewRegistrationState = "NotChecked";
            ReviewObservation = _queueSnapshot.Reviews is { Count: > 0 } reviews ? reviews[^1].Evidence : "";
            ElapsedTime = "—";
            AttentionFailureCode = "";
            AttentionExitCode = null;
            if (unresolved is not null)
            {
                AttentionFailureCode = unresolved.FailureCode;
                AttentionExitCode = unresolved.ExitCode;
                if (!string.IsNullOrWhiteSpace(unresolved.Message)) AttentionDetails = unresolved.Message;
                if (unresolved.StartedAt is { } start && unresolved.FinishedAt is { } end && end >= start)
                    ElapsedTime = (end - start).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
            }
            IsProgressOpen = true;
            OnPropertyChanged(nameof(CanOpenLatestAppxLog));
            if (restart is not null)
                await VerifyRestartOnRecoveryAsync(_queueSnapshot.QueueId, restart);
            else if (unresolved is not null)
                await ObserveRecoveredRegistrationAsync(_queueSnapshot.QueueId, unresolved);
        }
        catch (Exception ex)
        {
            // A corrupt journal must not permit an overlapping destructive operation.
            _recoveringQueue = true;
            OperationState = UninstallOperationState.NeedsUserAttention;
            SetWebNotice("Queue recovery requires manual review: " + ex.Message, true);
        }
    }

    private static QueueJournalItem? LastStartedItem(IReadOnlyList<QueueJournalItem> items)
    {
        for (var index = items.Count - 1; index >= 0; index--)
            if (items[index].StartedAt is not null) return items[index];
        return null;
    }

    private QueueCheckpointWriter? _queueWrites;

    private Task SaveQueueAsync(QueueJournalSnapshot snapshot) =>
        _queueWrites?.WriteAsync(snapshot) ?? Task.Run(() => _journal.Save(snapshot));

    private Task UpdateQueueItem(InstalledApp app, UninstallOperationState state, string message = "", int? exitCode = null, string failureCode = "")
    {
        OperationState = state;
        if (_queueSnapshot is null) throw new InvalidOperationException("Queue snapshot unavailable.");
        var now = DateTimeOffset.Now;
        _queueSnapshot = _queueSnapshot with
        {
            StopRequested = StopBatchAfterCurrent,
            Items = _queueSnapshot.Items.Select(item => item.App.Id != app.Id ? item : item with
            {
                State = state, StartedAt = item.StartedAt ?? now,
                FinishedAt = state is UninstallOperationState.Completed or UninstallOperationState.Partial or UninstallOperationState.Failed or UninstallOperationState.Cancelled or UninstallOperationState.NotInstalled ? now : null,
                Message = message, ExitCode = exitCode, FailureCode = failureCode,
                RegistrationGeneration = item.RegistrationGeneration ?? app.RegistrationGeneration
            }).ToArray()
        };
        var saved = SaveQueueAsync(_queueSnapshot);
        OnPropertyChanged(nameof(QueueItems)); OnPropertyChanged(nameof(QueueRemaining));
        return saved;
    }

#if ENGINE_TESTS
    internal
#else
    private
#endif
    async Task RunQueueAsync(List<InstalledApp> queue, bool quiet, bool scanResiduals,
        Func<InstalledApp, Task<UninstallService.UninstallResult>>? fixtureExecutor = null,
        bool? protect = null, bool? deep = null)
    {
        if (_disposed || queue.Count == 0 || IsBatchRunning || IsUnregisteredBusy || IsCleaningResiduals || IsResidualOpen) return;
        if (IsInstallationRecording) { SetWebNotice(UiStrings.Get(LanguageCode, "monitorFinishBeforeRemoval"), true); return; }
        IsQueuePreview = fixtureExecutor is not null;
        if (fixtureExecutor is not null && queue.Any(app => app.Source != "Fixture" || !string.IsNullOrWhiteSpace(app.UninstallString)))
            throw new InvalidOperationException("Only isolated command-free fixtures may use the test executor.");
        using var lease = _journal.AcquireExecutionLease();
        if (_recoveringQueue || QueueJournal.NeedsReview(_journal.ReadUnderLease()))
        { IsProgressOpen = true; SetWebNotice(LanguageCode == "ar" ? "توجد عملية غير محسومة تحتاج مراجعة أولًا." : "An unresolved operation needs review first.", true); return; }
        if (fixtureExecutor is null && UninstallService.HasPendingOperation)
        {
            SetWebNotice(LanguageCode == "ar" ? "توجد أداة إزالة لم يُثبت انتهاؤها بعد. أعد التحقق من المحاولة السابقة؛ لم يبدأ أي برنامج جديد."
                : "An earlier uninstaller has not completed reliably. Recheck that attempt; no new application was started.", true);
            return;
        }
        var now = DateTimeOffset.Now;
        _queueSnapshot = new(Guid.NewGuid().ToString("N"), now, true, false,
            queue.Select(app => new QueueJournalItem(Guid.NewGuid().ToString("N"), app, UninstallOperationState.Idle, null, null,
                RegistrationGeneration: app.RegistrationGeneration)).ToArray());
        _queueWrites = new(_journal.Save);
        IsBatchRunning = true; IsBatchQueue = true; BatchResults.Clear();
        ProtectionReport = null;
        OnPropertyChanged(nameof(CanOpenSystemRestore)); OnPropertyChanged(nameof(ProtectionWarning));
        _queueControl = new(); _closeAfterReview = false;
        LastInsertedRecordId = 0;
        LastResidualDeletedCount = 0;
        LastResidualKeptCount = 0;
        LastResidualDeletedBytes = 0;
        LastResidualDeletedRegistryCount = 0;
        LastResidualDeletedFileBytes = 0;
        ResidualDeletionAttempted = false;
        ResidualDeleteProcessedCount = 0;
        ResidualDeleteTotalCount = 0;
        LastResidualSkippedCount = 0;
        LastResidualFailedCount = 0;
        ResidualDeleteCurrentApp = "";
        _cleanupApp = null;
        ResidualReviewGroups = [];
        ResidualDeletedByApp.Clear();
        _residualReviewQueue = [];
        var verifiedRemovals = new List<(InstalledApp App, int RecordId)>();
        var shortcutSnapshots = new Dictionary<string, DesktopShortcutCleanupService.Snapshot>(StringComparer.Ordinal);
        var registryEvidence = new Dictionary<string, RegistryResidualEvidence>(StringComparer.Ordinal);
        AttentionDetails = ""; AttentionFailureCode = ""; AttentionExitCode = null;
        BatchState = BatchQueueState.Running; StopBatchAfterCurrent = false;
        OperationState = UninstallOperationState.Preparing;
        BatchTotal = queue.Count; BatchCompleted = 0;
        _queueStartedAt = DateTime.Now; ElapsedTime = "00:00:00"; _queueClock.Start();
        IsProgressOpen = true; IsCurrentOperationIndeterminate = true;
        ProgressTitle = UiStrings.Get(LanguageCode, "queueTitle"); ProgressLogs.Clear();
        OnPropertyChanged(nameof(QueueItems));
        try
        {
            await SaveQueueAsync(_queueSnapshot);
            foreach (var app in queue)
            {
                if (_queueControl.StopRequested) break;
                var key = string.IsNullOrWhiteSpace(app.RegistryKeyPath) ? app.Id : app.RegistryKeyPath;
                var icon = app.IconImage;
                if (icon is { IsFrozen: false }) icon = icon.CanFreeze ? (System.Windows.Media.ImageSource)icon.GetAsFrozen() : null;
                app.CachedIconPath = await Task.Run(() => _iconCache.PersistIcon(key, icon, app.Name));
            }
            if (fixtureExecutor is null)
            {
                PreparingProtection = true;
                OnPropertyChanged(nameof(CanCancelCurrent));
                CurrentStage = ProgressStatus = UiStrings.Get(LanguageCode, "protectionPreparing");
                ProgressApp = null;
                ProtectionReport = await _queueProtection.PrepareAsync(_queueSnapshot.QueueId, now, queue,
                    protect ?? ProtectBeforeUninstall, () => _queueControl.StopRequested);
                ProtectionReport = await _queueProtection.ResolveRestoreAsync(ProtectionReport, AskRestoreDecisionAsync, () => _queueControl.StopRequested);
                if (ProtectionReport.Decision == "Cancel") StopBatch();
                PreparingProtection = false;
                OnPropertyChanged(nameof(CanCancelCurrent)); OnPropertyChanged(nameof(ProtectionWarning));
                try
                {
                    _db.AddRecord(new UninstallRecord
                    {
                        AppId = _queueSnapshot.QueueId, AppName = "Queue protection", Outcome = "QueueProtection",
                        UninstallDate = now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
                        Notes = JsonSerializer.Serialize(ProtectionReport)
                    });
                    OnPropertyChanged(nameof(HistoryCount));
                }
                catch (Exception ex)
                {
                    Debug.WriteLine(ex);
                    SetWebNotice(UiStrings.Get(LanguageCode, "protectionHistoryFailed"), true);
                }
            }
            var runResult = await BatchUninstallCoordinator.RunAsync(queue, async app =>
            {
                ProgressApp = app;
                ReviewRegistrationState = "NotChecked"; ReviewObservation = "";
                _uninstallCts?.Dispose(); _uninstallCts = new();
                var operationId = _queueSnapshot!.Items.First(entry => entry.App.Id == app.Id).OperationId;
                var backup = ProtectionReport?.Backups.ElementAtOrDefault(queue.IndexOf(app))?.File;
                var reportedStage = (int)UninstallOperationState.Preparing;
                var acceptProgress = true;
                var cancellation = _uninstallCts.Token;
                async Task<UninstallService.UninstallResult> ExecuteAttempt()
                {
                    var result = await QueueCheckpointWriter.AfterCheckpointAsync(
                        UpdateQueueItem(app, UninstallOperationState.Preparing),
                        () => fixtureExecutor is not null ? fixtureExecutor(app) : _uninstaller.UninstallAsync(app, quiet,
                        progress: new DispatcherProgress<string>(_dispatcher, message =>
                        {
                            if (!acceptProgress) return;
                            var shown = LocalizeEngineProgress(message, app);
                            CurrentStage = shown; ProgressStatus = shown;
                            ProgressLogs.Add($"[{DateTime.Now:HH:mm:ss}] {shown}");
                        }),
                        state: new UninstallDiagnostics.Forward<UninstallOperationState>(
                            state => Volatile.Write(ref reportedStage, (int)state), new DispatcherProgress<UninstallOperationState>(_dispatcher, state =>
                        {
                            if (acceptProgress) _ = UpdateQueueItem(app, state);
                        })),
                        stopRequested: () => _queueControl.StopRequested, ct: cancellation,
                        operationId: operationId), cancellation);

                    if (fixtureExecutor is not null && BatchUninstallCoordinator.Classify(result) == BatchItemState.NeedsAttention)
                    {
                        await UpdateQueueItem(app, UninstallOperationState.NeedsUserAttention,
                            UninstallService.FormatResultEvidence(result), result.ObservedExitCode, result.DiagnosticCode);
                        CurrentStage = ProgressStatus = LanguageCode == "ar"
                            ? "تعذر تأكيد انتهاء أداة الإزالة. الطابور متوقف للمراجعة؛ لن يبدأ البرنامج التالي."
                            : "Completion is uncertain. The queue is paused for review; the next application will not start.";
                        await ObserveReviewRegistrationAsync(app, result.AppxObservation);
                        // Only the explicit UI fixture keeps a live review open. A real
                        // engine result always releases the queue and preserves its evidence.
                        var reviewed = await _queueControl.WaitForReviewAsync();
                        if (reviewed is not null) result = reviewed;
                    }
                    return result;
                }
                UninstallService.UninstallResult result;
                try
                {
                    (LastInsertedRecordId, result) = await UninstallAttemptHistory.RunAsync(_db, app, operationId, backup,
                        ExecuteAttempt, () => (UninstallOperationState)Volatile.Read(ref reportedStage), cancellation);
                }
                finally { acceptProgress = false; }
                AttentionDetails = result.Error;
                AttentionFailureCode = result.DiagnosticCode;
                AttentionExitCode = result.ObservedExitCode;
                if (!result.Success)
                    ProgressLogs.Add($"[{DateTime.Now:HH:mm:ss}] {UninstallService.FormatResultEvidence(result).ReplaceLineEndings(" | ")}");

                var item = BatchUninstallCoordinator.ToItemResult(app, result);
                var itemState = item.State;
                var terminal = itemState switch
                { BatchItemState.Succeeded => UninstallOperationState.Completed, BatchItemState.Partial => UninstallOperationState.Partial,
                    BatchItemState.Cancelled => UninstallOperationState.Cancelled,
                    BatchItemState.Skipped => UninstallOperationState.NotInstalled,
                    BatchItemState.NeedsAttention => UninstallOperationState.NeedsUserAttention, _ => UninstallOperationState.Failed };
                var evidence = UninstallService.FormatResultEvidence(result);
                await UpdateQueueItem(app, terminal, evidence, item.ExitCode, item.FailureCode);
                if (fixtureExecutor is null && itemState == BatchItemState.NeedsAttention)
                    await ObserveReviewRegistrationAsync(app, result.AppxObservation);
                BatchCompleted++;
                _dispatcher.Invoke(() => BatchResults.Add(ToBatchDisplay(item)));
                if (result.Success && result.Verification == VerificationStatus.VerifiedRemoved)
                {
                    verifiedRemovals.Add((app, LastInsertedRecordId));
                    if (result.ShortcutSnapshot is not null) shortcutSnapshots[app.Id] = result.ShortcutSnapshot;
                    if (result.RegistryEvidence is not null) registryEvidence[app.Id] = result.RegistryEvidence;
                }
                if (result.Verification == VerificationStatus.VerifiedRemoved)
                {
                    _dispatcher.Invoke(() => { _allApps.Remove(app); Apps.Remove(app); app.IsBatchSelected = false; UpdateCounts(); });
                }
                OnPropertyChanged(nameof(BatchProgressPercent)); OnPropertyChanged(nameof(BatchProgressText));
                return result;
            }, () => _queueControl.StopRequested);

            BatchResults = new ObservableCollection<BatchResultDisplay>(runResult.Items.Select(ToBatchDisplay));
            _queueSnapshot = _queueSnapshot with
            {
                Active = runResult.CriticalFailure, StopRequested = StopBatchAfterCurrent || runResult.CriticalFailure,
                Items = _queueSnapshot.Items.Select(item => item.StartedAt is null
                    ? item with { State = UninstallOperationState.Cancelled, FinishedAt = DateTimeOffset.Now, Message = "Not started." } : item).ToArray()
            };
            if (runResult.CriticalError is { } detail)
            {
                AttentionDetails = detail;
                _queueSnapshot = _queueSnapshot with { Reviews = (_queueSnapshot.Reviews ?? [])
                    .Append(new QueueReviewEvent(DateTimeOffset.UtcNow, CriticalQueueFailureAction, detail)).ToArray() };
                ProgressLogs.Add($"[{DateTime.Now:HH:mm:ss}] {detail}");
            }
            await SaveQueueAsync(_queueSnapshot);
            BatchState = runResult.State;
            OperationState = runResult.CriticalFailure || runResult.NeedsUserAttention ? UninstallOperationState.NeedsUserAttention
                : runResult.Failed > 0 || runResult.Partial > 0 ? UninstallOperationState.Failed : runResult.Stopped ? UninstallOperationState.Cancelled : UninstallOperationState.Completed;
            ProgressStatus = CurrentStage = UiStrings.Get(LanguageCode, runResult.CriticalFailure ? "queueCriticalError"
                : runResult.NeedsUserAttention ? "queueNeedsAttention" : runResult.Stopped ? "queueStoppedAfter" : "queueFinished");
            ProgressLogs.Add($"[{DateTime.Now:HH:mm:ss}] {ProgressStatus}");
            OnPropertyChanged(nameof(QueueItems)); OnPropertyChanged(nameof(HistoryCount));
            if (UseWebUi && fixtureExecutor is null && runResult.State == BatchQueueState.Succeeded)
                await Task.Delay(450);
            if (!runResult.CriticalFailure && !runResult.NeedsUserAttention && scanResiduals)
            {
                if (UseWebUi || queue.Count > 1) await ReviewQueueResidualsAsync(queue, verifiedRemovals, shortcutSnapshots, registryEvidence, deep ?? DeepResidualScan);
                else if (queue.Count == 1 && verifiedRemovals.Count > 0)
                    await ReviewSingleResidualsAsync(verifiedRemovals[0].App, verifiedRemovals[0].RecordId);
            }
        }
        catch (Exception ex)
        {
            OperationState = UninstallOperationState.NeedsUserAttention;
            BatchState = BatchQueueState.CriticalFailure;
            ProgressStatus = CurrentStage = ex.Message;
            SetWebNotice(ex.Message, true);
            // Leave the journal active: a restart must show interrupted evidence.
        }
        finally
        {
            try { await _queueWrites.DrainAsync(); }
            catch (Exception ex)
            {
                BatchState = BatchQueueState.CriticalFailure;
                OperationState = UninstallOperationState.NeedsUserAttention;
                ProgressStatus = CurrentStage = ex.Message;
                SetWebNotice(ex.Message, true);
            }
            _queueWrites = null;
            _queueClock.Stop(); IsBatchRunning = false; IsCurrentOperationIndeterminate = false; PreparingProtection = false;
            _uninstallCts?.Dispose(); _uninstallCts = null;
            if (_closeAfterReview) IsProgressOpen = false;
            OnPropertyChanged(nameof(QueueRemaining)); OnPropertyChanged(nameof(CanCancelCurrent));
            OnPropertyChanged(nameof(HasPendingQueueReview)); OnPropertyChanged(nameof(NeedsQueueReview));
            OnPropertyChanged(nameof(CanOpenSystemRestore));
            OnPropertyChanged(nameof(CanOpenLatestAppxLog));
        }
    }

    [RelayCommand]
    private void OpenSystemRestore()
    {
        if (!CanOpenSystemRestore) return;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "rstrui.exe")) { UseShellExecute = true });
            if (process is null) throw new InvalidOperationException();
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            SetWebNotice(UiStrings.Get(LanguageCode, "protectionOpenFailed"), true);
        }
    }

    [RelayCommand]
    private void OpenLatestAppxLog()
    {
        if (CanOpenLatestAppxLog && QueueItems.LastOrDefault(HasAppxLog) is { } item)
            OpenAppxLog(item.OperationId);
    }

    internal void OpenAppxLog(string operationId)
    {
        var item = IsProgressOpen && (!IsBatchRunning || NeedsQueueReview)
            ? QueueItems.FirstOrDefault(item => item.OperationId == operationId && UninstallService.IsAppx(item.App)) : null;
        OpenAppxLogFile(item?.OperationId);
    }

    internal void OpenAppxLogFile(string? operationId)
    {
        var path = operationId is null ? null : AppxAttemptLog.ExistingPath(operationId);
        if (path is not null)
        {
            try
            {
                var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe")) { UseShellExecute = false };
                start.ArgumentList.Add(path);
                using var process = Process.Start(start);
                if (process is not null) return;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { }
        }
        SetWebNotice(UiStrings.Get(LanguageCode, "appxLogUnavailable"), true);
    }

    private async Task ReviewSingleResidualsAsync(InstalledApp app, int recordId)
    {
        OperationState = UninstallOperationState.ScanningResiduals;
        ResidualState = ResidualScanState.Scanning;
        ResidualItems.Clear(); ResidualScannedLocations = 0;
        _db.UpdateResidualInfo(recordId, "ResidualScan:Scanning", 0, 0);
        CurrentStage = UiStrings.Get(LanguageCode, "scanningResiduals");
        using var scanStop = new CancellationTokenSource();
        _queueScanStop = scanStop;
        ResidualScanResult scan;
        try { scan = await _residualScanner.ScanResidualsAsync(app,
            new DispatcherProgress<ResidualScanService.ScanProgress>(_dispatcher, value =>
            { ResidualScanStage = LocalizeResidualStage(value.Stage); ResidualScannedLocations = value.ScannedLocations; }),
            DeepResidualScan, scanStop.Token); }
        finally { _queueScanStop = null; }
        ResidualState = scan.State;
        ResidualScannedLocations = scan.ScannedLocations;
        ResidualStatusMessage = scan.Message(LanguageCode);
        _db.UpdateResidualScanStatus(recordId, scan.StorageStatus, scan.Error);
        if (scan.State == ResidualScanState.CompletedWithFindings)
        {
            ResidualItems = new(scan.Items);
            foreach (var item in ResidualItems) item.PropertyChanged += ResidualItemChanged;
            _cleanupApp = app;
            ResidualStatusMessage = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                UiStrings.Get(LanguageCode, "foundResidualsStatus"), scan.Items.Count, app.Name, ResidualScannedLocations);
            IsResidualOpen = true;
        }
        else SetWebNotice(scan.Message(LanguageCode), scan.State == ResidualScanState.Failed);
        OperationState = UninstallOperationState.Completed;
    }

    public async Task RetryQueueVerificationAsync()
    {
        if (VerificationRetrying || !NeedsQueueReview || IsBatchRunning && ProgressApp is null) return;
        VerificationRetrying = true;
        try
        {
            if (!IsBatchRunning)
            {
                var observations = new List<string>();
                var verifiedOperationIds = new HashSet<string>(StringComparer.Ordinal);
                if (ProgressApp is { } app && (UninstallService.HasPendingOperation || UninstallService.HasCompletedReviewEvidence(app.Id)))
                {
                    var retry = await _uninstaller.RetryVerificationAsync(app);
                    AttentionDetails = UninstallService.FormatResultEvidence(retry);
                    AttentionFailureCode = retry.DiagnosticCode;
                    AttentionExitCode = retry.ObservedExitCode;
                    observations.Add(AttentionDetails);
                    if (retry.Success && retry.Verification == VerificationStatus.VerifiedRemoved)
                    {
                        var completed = QueueItems.FirstOrDefault(item => item.App.Id == app.Id);
                        if (completed is not null && await ReconcileLaterRemovalAsync(completed, UninstallService.FormatResultEvidence(retry)))
                            verifiedOperationIds.Add(completed.OperationId);
                    }
                }
                var boot = QueueItems.Any(QueueReviewVerifier.IsRestartPending) ? await Task.Run(QueueReviewVerifier.LatestBoot) : null;
                foreach (var item in QueueItems.Where(item => QueueReviewVerifier.IsRestartPending(item) || QueueReviewVerifier.IsUnresolved(item)))
                {
                    var observation = QueueReviewVerifier.IsRestartPending(item)
                        ? await Task.Run(() => QueueReviewVerifier.ObserveAfterRestart(item, boot))
                        : await QueueReviewVerifier.ObserveAsync(item.App, item.OperationId, null, provider: _uninstaller.RegistrationProvider);
                    if (QueueReviewVerifier.IsRestartPending(item)) _restartAbsenceQueueId = observation.State == "Absent" ? ReviewQueueId : null;
                    ApplyRegistrationObservation(item.App, observation);
                    observations.Add(item.OperationId + " | " + item.App.Id + " | " + observation.State + " | " + observation.Evidence);
                    if (!verifiedOperationIds.Contains(item.OperationId) && observation.State == "Absent" && item.ExitCode == 0 &&
                        (item.FailureCode is "LauncherCompletedRemovalPending" or "RemovalUnverified") && item.State == UninstallOperationState.NeedsUserAttention &&
                        await ReconcileLaterRemovalAsync(item, "Later read-only Registry observation confirmed the exact uninstall identity is absent."))
                        verifiedOperationIds.Add(item.OperationId);
                }
                ReviewObservation = string.Join("\n", observations);
                if (verifiedOperationIds.Count > 0 && _queueSnapshot is not null && CanFinishRecoveredQueue(_queueSnapshot))
                {
                    _recoveringQueue = false;
                    bool failed = QueueItems.Any(i => i.State == UninstallOperationState.Failed);
                    bool skipped = QueueItems.Any(i => i.State != UninstallOperationState.Completed);
                    BatchState = failed ? BatchQueueState.PartialFailure : skipped ? BatchQueueState.CompletedWithSkips : BatchQueueState.Succeeded;
                    OperationState = failed ? UninstallOperationState.Failed : UninstallOperationState.Completed;
                    ProgressStatus = CurrentStage = UiStrings.Get(LanguageCode, "queueFinished");
                    AttentionDetails = ""; AttentionFailureCode = ""; AttentionExitCode = null;
                    BatchCompleted = QueueItems.Count(i => i.StartedAt is not null && i.FinishedAt is not null);
                    OnPropertyChanged(nameof(HasPendingQueueReview));
                    OnPropertyChanged(nameof(CanAcknowledgeReview));
                    OnPropertyChanged(nameof(CanPrepareRemaining));
                    return;
                }
                _queueSnapshot = _journal.RecordReview(ReviewQueueId, "ReadOnlyVerification", ReviewObservation);
                var stillPending = UninstallService.HasPendingOperation;
                SetWebNotice(UiStrings.Get(LanguageCode, stillPending ? "queueReviewStillRunning" : "queueReviewObservationOnly"), stillPending);
                return;
            }
            var result = await _uninstaller.RetryVerificationAsync(ProgressApp!);
            AttentionDetails = result.Error; AttentionFailureCode = result.DiagnosticCode; AttentionExitCode = result.ObservedExitCode;
            await ObserveReviewRegistrationAsync(ProgressApp!);
            if (result.Verification == VerificationStatus.Unknown || !_queueControl.TryResolve(result))
                SetWebNotice(ReviewRegistrationState == "Absent"
                    ? LanguageCode == "ar" ? "تسجيل التثبيت غير موجود حاليًا. حُدّثت القائمة؛ تبقى نتيجة المحاولة السابقة غير محسومة." : "The registration is currently absent. The catalog was updated; the historical attempt remains unresolved."
                    : LanguageCode == "ar" ? "لا يزال انتهاء أداة الإزالة غير محسوم. أوقف الطابور للانتقال إلى المراجعة؛ لن يبدأ برنامج آخر." : "Uninstaller completion remains unresolved. Stop the queue to review; no further application will start.", ReviewRegistrationState != "Absent");
        }
        finally { VerificationRetrying = false; }
    }

    private static bool CanFinishRecoveredQueue(QueueJournalSnapshot snapshot) =>
        !UninstallService.HasPendingOperation &&
        snapshot.Reviews?.Any(r => r.Action is CriticalQueueFailureAction or QueueJournal.CorruptJournalAction) != true &&
        !snapshot.Items.Any(i => QueueReviewVerifier.IsRestartPending(i) || QueueReviewVerifier.IsUnresolved(i));

    private async Task<bool> ReconcileLaterRemovalAsync(QueueJournalItem item, string evidence)
    {
        using var lease = _journal.AcquireExecutionLease();
        var current = _journal.ReadUnderLease();
        if (current?.QueueId != ReviewQueueId || !QueueJournal.NeedsReview(current) ||
            !current.Items.Any(saved => saved.OperationId == item.OperationId && QueueReviewVerifier.IsUnresolved(saved))) return false;
        var note = $"Later read-only verification ({DateTimeOffset.UtcNow:O}): confirmed removal.\n" + evidence;
        if (!_db.ReconcileVerifiedRemoval(item.OperationId, note)) return false;

        var review = item.OperationId + " | " + item.App.Id + " | Absent | " + evidence;
        _queueSnapshot = _journal.RecordReviewUnderLease(ReviewQueueId, "LateVerification", review);
        _queueSnapshot = _queueSnapshot with
        {
            Items = _queueSnapshot.Items.Select(saved => saved.OperationId != item.OperationId ? saved : saved with
            {
                State = UninstallOperationState.Completed,
                FinishedAt = DateTimeOffset.UtcNow,
                Message = "A later read-only verification confirmed removal. " + evidence,
                FailureCode = "",
                ExitCode = item.ExitCode ?? 0
            }).ToArray()
        };
        if (CanFinishRecoveredQueue(_queueSnapshot)) _queueSnapshot = _queueSnapshot with { Active = false };
        await SaveQueueAsync(_queueSnapshot);
        BatchResults = new ObservableCollection<BatchResultDisplay>(BatchResults.Select(result =>
            result.App.Id == item.App.Id
                ? ToBatchDisplay(new BatchItemResult(item.App, BatchItemState.Succeeded, evidence, item.ExitCode, ""))
                : result));
        OnPropertyChanged(nameof(QueueItems)); OnPropertyChanged(nameof(HistoryCount));
        return true;
    }

    private async Task ObserveRecoveredRegistrationAsync(string queueId, QueueJournalItem item)
    {
        if (VerificationRetrying) return;
        VerificationRetrying = true;
        try
        {
            var observation = await QueueReviewVerifier.ObserveAsync(item.App, item.OperationId, null, provider: _uninstaller.RegistrationProvider);
            if (!NeedsQueueReview || ReviewQueueId != queueId) return;
            ApplyRegistrationObservation(item.App, observation);
            ReviewObservation = $"{item.OperationId} | {item.App.Id} | {observation.State} | {observation.Evidence}";
            _queueSnapshot = _journal.RecordReview(queueId, "ReadOnlyVerification", ReviewObservation);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
        { SetWebNotice(ex.Message, true); }
        finally { VerificationRetrying = false; }
    }

    private async Task VerifyRestartOnRecoveryAsync(string queueId, QueueJournalItem item)
    {
        if (VerificationRetrying) return;
        VerificationRetrying = true;
        try
        {
            var boot = await Task.Run(QueueReviewVerifier.LatestBoot);
            if (!QueueReviewVerifier.BootFollowedAttempt(item, boot) || !NeedsQueueReview || ReviewQueueId != queueId) return;
            var marker = FormattableString.Invariant($"{item.OperationId} | boot {boot:O} | ");
            var observation = await Task.Run(() => QueueReviewVerifier.ObserveAfterRestart(item, boot));
            if (!NeedsQueueReview || ReviewQueueId != queueId) return;
            ReviewObservation = marker + observation.State + " | " + observation.Evidence;
            if (_queueSnapshot?.Reviews?.LastOrDefault(review => review.Action == "PostRestartVerification")?.Evidence != ReviewObservation)
                _queueSnapshot = _journal.RecordReview(queueId, "PostRestartVerification", ReviewObservation);
            ApplyRegistrationObservation(item.App, observation);
            _restartAbsenceQueueId = observation.State == "Absent" ? queueId : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
        { SetWebNotice(ex.Message, true); }
        finally { VerificationRetrying = false; }
    }

    private void ApplyRegistrationObservation(InstalledApp app, QueueReviewObservation observation)
    {
        if (ProgressApp?.Id == app.Id) ReviewRegistrationState = observation.State;
        var updated = InventoryIntegrity.ReconcileRegistration(_allApps, app, observation.State);
        if (updated.Count == _allApps.Count) return;
        _allApps = updated; ApplyFilterAndSort(); UpdateCounts();
    }

    private async Task ObserveReviewRegistrationAsync(InstalledApp app, MsixDeploymentService.PackageState? observedPackage = null)
    {
        var queueId = ReviewQueueId;
        var operationId = QueueItems.FirstOrDefault(item => item.App.Id == app.Id)?.OperationId;
        var observation = await QueueReviewVerifier.ObserveAsync(app, operationId, observedPackage, _uninstaller.RegistrationProvider);
        if (_queueSnapshot?.QueueId != queueId || ProgressApp?.Id != app.Id) return;
        ApplyRegistrationObservation(app, observation);
        ReviewObservation = app.Id + " | " + observation.State + " | " + observation.Evidence;
        // The running queue owns the journal lease. Save its observation without
        // trying to reacquire that lease, and without changing any item outcome.
        _queueSnapshot = _queueSnapshot with { Reviews = (_queueSnapshot.Reviews ?? [])
            .Append(new QueueReviewEvent(DateTimeOffset.UtcNow, "ReadOnlyVerification", ReviewObservation)).ToArray() };
        await SaveQueueAsync(_queueSnapshot);
    }

    public void OpenQueueReview()
    {
        if (IsBatchRunning) { IsProgressOpen = true; return; }
        _ = RecoverInterruptedQueueAsync();
    }

    public void AcknowledgeUnresolvedQueue(string expectedQueueId, bool prepareRemaining = false)
    {
        if (!CanAcknowledgeReview || expectedQueueId != ReviewQueueId)
            throw new InvalidOperationException("Acknowledge only the displayed stopped queue.");
        HashSet<string>? remaining = null;
        if (prepareRemaining)
        {
            if (!CanPrepareRemaining || QueueItems.LastOrDefault(QueueReviewVerifier.IsRestartPending) is not { } restart ||
                UninstallRegistration.Read(restart.App.RegistryKeyPath).State != UninstallRegistration.Presence.Absent)
                throw new InvalidOperationException(UiStrings.Get(LanguageCode, "queueReviewUncertain"));
            remaining = QueueReviewVerifier.SelectRemaining(QueueItems, _allApps);
        }
        if ((ProgressApp is not null && !_uninstaller.TryReleaseCompletedReview(ProgressApp)) || UninstallService.HasPendingOperation)
            throw new InvalidOperationException(UiStrings.Get(LanguageCode, "queueReviewStillRunning"));
        _queueControl.RequestStop();
        _queueSnapshot = _journal.RecordReview(expectedQueueId, "AcknowledgedUnresolved", "User acknowledged unresolved status. This is not a successful uninstall. No pending item was started.");
        _recoveringQueue = false; StopBatchAfterCurrent = true;
        IsProgressOpen = false; IsBatchQueue = false;
        if (remaining is not null)
        {
            SearchText = "";
            SetCategory("All");
            foreach (var app in _allApps) app.IsBatchSelected = remaining.Contains(app.Id);
        }
        SetWebNotice(UiStrings.Get(LanguageCode, remaining?.Count > 0 ? "queueReviewRemainingPrepared" : "queueReviewAcknowledged"));
        OnPropertyChanged(nameof(NeedsQueueReview)); OnPropertyChanged(nameof(HasPendingQueueReview));
    }

    public void MarkQueueForReview()
    {
        if (!IsBatchRunning && _queueSnapshot is not null && NeedsQueueReview)
            _queueSnapshot = _journal.RecordReview(ReviewQueueId, "KeepPending", "User kept the unresolved operation pending for review.");
        // While running, finish the paused queue and keep the review visible so
        // explicit acknowledgment becomes available. A stopped review may be closed.
        _closeAfterReview = !IsBatchRunning;
        _queueControl.RequestStop();
        StopBatch();
        // Recovery evidence is deliberately retained. A new queue cannot silently clear it.
        if (!IsBatchRunning) IsProgressOpen = false;
    }

#if DEBUG || ENGINE_TESTS
    // Explicit command-line QA only; no executable commands or real applications.
    public Task ShowAttentionFixtureAsync()
    {
        var queue = Enumerable.Range(1, 3).Select(index => new InstalledApp
        { Id = "AttentionFixture_" + index, Name = "Isolated queue test " + index, Source = "Fixture", RegistryHive = "Fixture" }).ToList();
        _allApps = queue; ObserveSelection(queue); ApplyFilterAndSort(); UpdateCounts();
        HasConfirmedInventory = true; InventoryState = "Loaded";
        return RunQueueAsync(queue, false, false, _ => Task.FromResult(new UninstallService.UninstallResult(false, -3,
            VerificationStatus.Unknown, "Synthetic verification uncertainty.", "Explicit UI test fixture; no uninstaller was launched.", "FixtureUncertain")));
    }
#endif
}
