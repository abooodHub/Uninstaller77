using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinUninstaller.Models;
using WinUninstaller.Services;

namespace WinUninstaller.ViewModels;

public partial class HistoryViewModel : ObservableObject, IDisposable
{
    private readonly DatabaseService _db;
    internal const int PageSize = 100;
    private readonly Stack<long> _pageStarts = new();
    private long _pageStart;
    [ObservableProperty] private string _search = "";
    partial void OnSearchChanged(string value) => StartPageLoad(null, 0, debounce: true);
    internal bool CanExport => !_closed && !IsReading && LoadError.Length == 0 && Records.Count > 0;
    public bool CanClear => CanExport && Search.Length == 0;

    internal Task<List<UninstallRecord>> ExportRowsAsync()
    {
        if (!CanExport) throw new InvalidOperationException(PageNotice);
        var include = ShowTestRecords;
        var search = Search;
        return Task.Run(() => _db.GetHistory(include, search));
    }
    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private int _pageNumber = 1;
    [ObservableProperty] private bool _hasOlderPage;
    [ObservableProperty] private bool _hasNewerPage;

    [ObservableProperty]
    private ObservableCollection<HistoryItemViewModel> _records = [];

    [ObservableProperty]
    private bool _isEmpty = true;

    [ObservableProperty]
    private bool _isDetailsOpen;

    [ObservableProperty]
    private HistoryItemViewModel? _selectedItem;

    [ObservableProperty]
    private bool _showTestRecords;

    [ObservableProperty] private string _languageCode = "en";

    public string HistoryTitle => UiStrings.Get(LanguageCode, "history");
    public string HistoryDescription => UiStrings.Get(LanguageCode, "historyDescription");
    public string ShowTestRecordsLabel => UiStrings.Get(LanguageCode, "showTestRecords");
    public string RefreshLabel => UiStrings.Get(LanguageCode, "refresh");
    public string MoreActionsLabel => UiStrings.Get(LanguageCode, "moreActions");
    public string ClearHistoryLabel => UiStrings.Get(LanguageCode, "clearHistory");
    public string ApplicationLabel => UiStrings.Get(LanguageCode, "application");
    public string InstallerTypeLabel => UiStrings.Get(LanguageCode, "installerType");
    public string ResultLabel => UiStrings.Get(LanguageCode, "result");
    public string ResidualStatusLabel => UiStrings.Get(LanguageCode, "residualStatus");
    public string DateTimeLabel => UiStrings.Get(LanguageCode, "dateTime");
    public string ActionsLabel => UiStrings.Get(LanguageCode, "actions");
    public string NoHistoryLabel => UiStrings.Get(LanguageCode, "noHistory");
    public string HistoryHintLabel => UiStrings.Get(LanguageCode, "historyHint");
    public string DetailsActionLabel => UiStrings.Get(LanguageCode, "detailsAction");
    public string UninstallDateLabel => UiStrings.Get(LanguageCode, "uninstallDate");
    public string ExitCodeLabel => UiStrings.Get(LanguageCode, "exitCode");
    public string ResidualCleanupLabel => UiStrings.Get(LanguageCode, "residualCleanup");
    public string RetainedIconLabel => UiStrings.Get(LanguageCode, "retainedIcon");
    public string ExecutionNotesLabel => UiStrings.Get(LanguageCode, "executionNotes");
    public string CloseLabel => UiStrings.Get(LanguageCode, "close");
    public string OlderPageLabel => UiStrings.Get(LanguageCode, "historyOlderPage");
    public string NewerPageLabel => UiStrings.Get(LanguageCode, "historyNewerPage");
    public string PageRange => FormattableString.Invariant(
        $"{(IsEmpty ? 0 : (PageNumber - 1) * PageSize + 1)}–{(PageNumber - 1) * PageSize + Records.Count} / {TotalCount}");

    partial void OnLanguageCodeChanged(string value)
    {
        foreach (var name in new[] { nameof(HistoryTitle), nameof(HistoryDescription), nameof(ShowTestRecordsLabel), nameof(RefreshLabel), nameof(MoreActionsLabel), nameof(ClearHistoryLabel), nameof(ApplicationLabel), nameof(InstallerTypeLabel), nameof(ResultLabel), nameof(ResidualStatusLabel), nameof(DateTimeLabel), nameof(ActionsLabel), nameof(NoHistoryLabel), nameof(HistoryHintLabel), nameof(DetailsActionLabel), nameof(UninstallDateLabel), nameof(ExitCodeLabel), nameof(ResidualCleanupLabel), nameof(RetainedIconLabel), nameof(ExecutionNotesLabel), nameof(CloseLabel) }) OnPropertyChanged(name);
        OnPropertyChanged(nameof(PageNotice));
        OnPropertyChanged(nameof(OlderPageLabel));
        OnPropertyChanged(nameof(NewerPageLabel));
        foreach (var item in Records) item.LanguageCode = value;
    }

    partial void OnShowTestRecordsChanged(bool value) => LoadHistory();
    partial void OnTotalCountChanged(int value) => OnPropertyChanged(nameof(PageRange));

    private readonly bool _background;
    private readonly SemaphoreSlim _reader = new(1, 1);
    private readonly Func<bool, long?, int, string, List<UninstallRecord>> _readPage;
    private CancellationTokenSource? _currentRead;
    private bool _closed;
    private int _activeReads;
    private int _readerDisposed;
    internal Task PendingPage { get; private set; } = Task.CompletedTask;
    [ObservableProperty] private string _loadError = "";
    [ObservableProperty] private bool _isReading;
    public string PageNotice => IsReading ? UiStrings.Get(LanguageCode, "historyLoading") :
        LoadError.Length > 0 ? UiStrings.Get(LanguageCode, "historyFailed") + " " + LoadError : "";
    partial void OnIsReadingChanged(bool value)
    {
        OnPropertyChanged(nameof(PageNotice));
        OnPropertyChanged(nameof(CanClear));
    }
    partial void OnLoadErrorChanged(string value) => OnPropertyChanged(nameof(PageNotice));

    public HistoryViewModel(DatabaseService db) : this(db, db.GetHistoryPage, Application.Current is not null) { }
    internal HistoryViewModel(DatabaseService db, Func<bool, long?, int, string, List<UninstallRecord>> readPage, bool background)
    { _db = db; _readPage = readPage; _background = background; }

    [RelayCommand]
    public void LoadHistory() => StartPageLoad(null, 0);

    private void StartPageLoad(long? beforeId, int direction, bool debounce = false)
    {
        if (_closed) return;
        _currentRead?.Cancel();
        Interlocked.Increment(ref _activeReads);
        var owner = _currentRead = new();
        var include = ShowTestRecords;
        var search = Search;
        IsReading = true;
        LoadError = "";
        CloseDetails();
        var pending = ReadAsync();
        if (_currentRead is null || ReferenceEquals(_currentRead, owner)) PendingPage = pending;

        async Task ReadAsync()
        {
            try
            {
                if (debounce && _background) await Task.Delay(120, owner.Token);
                await _reader.WaitAsync(owner.Token);
                try
                {
                    (List<HistoryItemViewModel> Rows, bool More, long Start, int Count) Query()
                    {
                        owner.Token.ThrowIfCancellationRequested();
                        var records = _readPage(include, beforeId, PageSize + 1, search);
                        var start = beforeId ?? (records.Count == 0 ? 0 : (long)records[0].Id + 1);
                        var count = direction == 0 ? _db.CountHistory(include, start, search) : 0;
                        var rows = new List<HistoryItemViewModel>();
                        foreach (var record in records.Take(PageSize))
                        {
                            owner.Token.ThrowIfCancellationRequested();
                            rows.Add(new(record));
                        }
                        return (rows, records.Count > PageSize, start, count);
                    }
                    var page = _background ? await Task.Run(Query, owner.Token) : Query();
                    if (owner.IsCancellationRequested || _closed) return;
                    if (direction != 0 && page.Rows.Count == 0) { LoadHistory(); return; }
                    if (direction == 0) { _pageStarts.Clear(); TotalCount = page.Count; }
                    else if (direction > 0) _pageStarts.Push(_pageStart);
                    else _pageStarts.Pop();
                    _pageStart = page.Start;
                    foreach (var row in page.Rows) row.LanguageCode = LanguageCode;
                    Records = new(page.Rows);
                    PageNumber = _pageStarts.Count + 1;
                    HasOlderPage = page.More;
                    HasNewerPage = _pageStarts.Count > 0;
                    IsEmpty = Records.Count == 0;
                    OnPropertyChanged(nameof(PageRange));
                }
                finally { _reader.Release(); }
            }
            catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (owner.IsCancellationRequested || _closed) return;
                Records = []; TotalCount = 0; IsEmpty = true; HasOlderPage = HasNewerPage = false;
                _pageStarts.Clear(); PageNumber = 1; LoadError = ex.Message;
                OnPropertyChanged(nameof(PageRange));
            }
            finally
            {
                if (ReferenceEquals(_currentRead, owner)) { _currentRead = null; IsReading = false; }
                owner.Dispose();
                if (Interlocked.Decrement(ref _activeReads) == 0) ReleaseClosedReader();
            }
        }
    }

    public void Dispose()
    {
        _closed = true;
        _currentRead?.Cancel();
        ReleaseClosedReader();
        GC.SuppressFinalize(this);
    }

    private void ReleaseClosedReader()
    {
        if (_closed && Volatile.Read(ref _activeReads) == 0 && Interlocked.Exchange(ref _readerDisposed, 1) == 0)
            _reader.Dispose();
    }

    internal async Task RefreshRecordAsync(int id)
    {
        if (_closed || IsReading) return;
        var page = Records;
        var index = page.ToList().FindIndex(row => row.Record.Id == id);
        if (index < 0) return;
        var row = await Task.Run(() => _db.GetRecord(id) is { } record ? new HistoryItemViewModel(record) : null);
        if (!_closed && !IsReading && ReferenceEquals(page, Records) && row is not null)
        {
            row.LanguageCode = LanguageCode;
            Records[index] = row;
            if (SelectedItem?.Record.Id == id) SelectedItem = row;
        }
    }

    internal int ReadReportCount() => _db.CountHistory(ShowTestRecords);
    internal Task<int> ReadReportCountAsync(bool include) => Task.Run(() => _db.CountHistory(include));

    internal List<UninstallRecord> ReadHealthHistory(int limit) => _db.GetResidualHistoryPage(limit);

    [RelayCommand]
    public void OpenOlderPage()
    {
        if (!IsReading && HasOlderPage && Records.Count > 0) StartPageLoad(Records[^1].Record.Id, 1);
    }

    [RelayCommand]
    public void OpenNewerPage()
    {
        if (!IsReading && _pageStarts.TryPeek(out var beforeId)) StartPageLoad(beforeId, -1);
    }

    [RelayCommand]
    public void OpenDetails(HistoryItemViewModel? item)
    {
        if (_closed || IsReading || item == null || !Records.Contains(item)) return;
        SelectedItem = item;
        IsDetailsOpen = true;
    }

    [RelayCommand]
    public void CloseDetails()
    {
        IsDetailsOpen = false;
        SelectedItem = null;
    }

    [RelayCommand]
    public void ClearAllHistory()
    {
        if (!CanClear) return;

        if (MessageBox.Show(
                UiStrings.Get(LanguageCode, "clearHistoryConfirm"),
                UiStrings.Get(LanguageCode, "clearHistoryTitle"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes && CanClear)
        {
            _db.ClearHistory();
            LoadHistory();
        }
    }
}

public partial class HistoryItemViewModel : ObservableObject
{
    public UninstallRecord Record { get; }

    [ObservableProperty]
    private ImageSource? _icon;

    [ObservableProperty] private string _languageCode = "en";
    partial void OnLanguageCodeChanged(string value)
    {
        OnPropertyChanged(nameof(StatusText)); OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(ResidualStatus)); OnPropertyChanged(nameof(Notes));
    }

    public HistoryItemViewModel(UninstallRecord record)
    {
        Record = record;
        if (record.Outcome == "QueueProtection") Protection = QueueProtectionReport.Read(record.Notes);

        CanRescan = ResidualHistoryIdentity.TryRestore(record, out _);
        if (record.InstallerType.Contains("MSIX", StringComparison.OrdinalIgnoreCase))
        {
            var line = record.Notes.Split('\n').LastOrDefault(value => value.StartsWith("Operation: ", StringComparison.Ordinal));
            var id = line?["Operation: ".Length..].Trim();
            AppxOperationId = id is not null && AppxAttemptLog.ExistingPath(id) is not null ? id : null;
        }
        Icon = !string.IsNullOrEmpty(record.CachedIconPath) ? IconCacheService.LoadPng(record.CachedIconPath) : null;
        Icon ??= IconExtractionService.GenerateAppAvatar(record.AppName);
    }

    internal bool CanRescan { get; }
    internal string? AppxOperationId { get; }
    internal QueueProtectionReport? Protection { get; }
    public string Name => Protection is null ? Record.AppName : UiStrings.Get(LanguageCode, "outcomeQueueProtection");
    public string Publisher => string.IsNullOrEmpty(Record.Publisher) ? UiStrings.Get(LanguageCode, "unknownPublisher") : Record.Publisher;
    public string Version => string.IsNullOrEmpty(Record.Version) ? "—" : Record.Version;
    public string Date => Record.UninstallDate;
    public string InstallerType => Record.InstallerType;
    public bool Success => Record.Success;
    public bool IsLegacyTestRecord => Record.AppId.Equals("DiagnosticTestApp", StringComparison.OrdinalIgnoreCase) ||
        Record.AppId.StartsWith("TestApp_", StringComparison.OrdinalIgnoreCase) ||
        Record.AppName.Equals("Automated SQLite Test App", StringComparison.OrdinalIgnoreCase);
    public string ResidualStatus => Protection is not null ? Protection.RegistryText(LanguageCode)
        : Record.ResidualStatus.StartsWith("ResidualPermanent:", StringComparison.Ordinal)
        ? string.Format(System.Globalization.CultureInfo.CurrentCulture,
            UiStrings.Get(LanguageCode, "residualHistoryDeleted"), Record.CleanedItemsCount)
        : Record.ResidualStatus.StartsWith("ResidualScan:", StringComparison.Ordinal)
        ? UiStrings.Get(LanguageCode, Record.ResidualStatus == "ResidualScan:Scanning" ? "residualScanIncomplete" : "residualScan" + Record.ResidualStatus[13..])
        : Record.InstallerType.Contains("MSIX", StringComparison.OrdinalIgnoreCase) && Record.ResidualStatus.StartsWith("Clean", StringComparison.OrdinalIgnoreCase)
            ? UiStrings.Get(LanguageCode, "residualScanUnsupported") : Record.ResidualStatus;
    public string OutcomeState => HistoryOutcome.Normalize(Record.Success, Record.Outcome);
    public string StatusText => Protection is not null ? Protection.RestoreText(LanguageCode)
        : IsLegacyTestRecord ? UiStrings.Get(LanguageCode, "testRecord") : UiStrings.Get(LanguageCode, "outcome" + OutcomeState);
    public string Notes => Protection?.Details(LanguageCode) ?? Record.Notes;
}
