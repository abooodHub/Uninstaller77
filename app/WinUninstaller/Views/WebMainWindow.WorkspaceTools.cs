using System.IO;
using Microsoft.Win32;
using WinUninstaller.Services;

namespace WinUninstaller.Views;

public partial class WebMainWindow
{
    private readonly WorkspaceToolsService _workspaceTools = new();
    private WorkspaceToolsService.Difference[]? _workspaceDifferences;
    private WorkspaceToolsService.Portable[] _portableCandidates = [];
    private string[] _restorePackageIds = [];
    private string? _portableRoot;
    private bool _workspaceBusy;

    private object WorkspaceToolsDto()
    {
        var apps = _apps.GetInventorySnapshot();
        var sizes = apps.Where(a => a.EstimatedSizeKB > 0).OrderByDescending(a => a.EstimatedSizeKB).Take(30)
            .Select(a => new { name = a.Name, sizeKb = a.EstimatedSizeKB }).ToArray();
        return new
        {
            busy = _workspaceBusy, storageUnavailable = _workspaceTools.StorageUnavailable, baseline = _workspaceTools.Baseline?.Created,
            differences = _workspaceDifferences?.Take(500), differenceCount = _workspaceDifferences?.Length,
            groups = _workspaceTools.Groups.Select(g => new { g.Name, count = g.Keys.Length }).ToArray(),
            selected = apps.Count(a => a.IsBatchSelected && a.CanUninstall),
            knownSizeCount = apps.Count(a => a.EstimatedSizeKB > 0), sizes,
            portableRoot = _portableRoot, portable = _portableCandidates.Select((p, index) => new { index, p.Name, p.Publisher, p.Path }).ToArray(),
            restorePackages = _restorePackageIds
        };
    }

    private void RequireWorkspaceInventory()
    {
        _apps.RequireMaintenanceIdle();
        if (CurrentWebPage != "control" || _workspaceBusy || !_apps.CanExportCurrentInventory)
            throw new InvalidOperationException("A complete current inventory is required.");
    }

    private void SaveWorkspaceBaseline()
    {
        RequireWorkspaceInventory();
        _workspaceTools.SaveBaseline(_apps.GetInventorySnapshot());
        _workspaceDifferences = null;
    }

    private async Task CompareWorkspaceBaselineAsync()
    {
        RequireWorkspaceInventory();
        if (_workspaceTools.Baseline is null) throw new InvalidOperationException("Save a baseline first.");
        _workspaceBusy = true;
        ScheduleState();
        try
        {
            await _apps.LoadAppsAsync();
            if (!_apps.CanExportCurrentInventory) throw new InvalidOperationException("The refreshed inventory is incomplete.");
            _workspaceDifferences = _workspaceTools.Compare(_apps.GetInventorySnapshot());
        }
        finally { _workspaceBusy = false; ScheduleState(); }
    }

    private void SaveWorkspaceGroup(string name)
    {
        RequireWorkspaceInventory();
        _workspaceTools.SaveGroup(name, _apps.GetInventorySnapshot().Where(a => a.IsBatchSelected));
    }

    private void ApplyWorkspaceGroup(string name)
    {
        RequireWorkspaceInventory();
        var group = _workspaceTools.Groups.SingleOrDefault(g => g.Name == name)
            ?? throw new InvalidDataException("Saved group was not found.");
        var keys = group.Keys.ToHashSet(StringComparer.Ordinal);
        _workspacePage = null;
        _main.NavigateTo("AllApps");
        _apps.SearchText = "";
        foreach (var app in _apps.GetInventorySnapshot())
            app.IsBatchSelected = app.CanUninstall && keys.Contains(WorkspaceToolsService.Key(app));
    }

    private async Task FindPortableWorkspaceAsync()
    {
        _apps.RequireMaintenanceIdle();
        if (CurrentWebPage != "control" || _workspaceBusy) return;
        var picker = new OpenFolderDialog { Title = _main.LanguageCode == "ar" ? "اختر مجلد البرامج المحمولة" : "Choose a portable programs folder" };
        if (picker.ShowDialog(this) != true) return;
        _workspaceBusy = true;
        _portableRoot = picker.FolderName;
        _portableCandidates = [];
        ScheduleState();
        var inventory = _apps.GetInventorySnapshot();
        try
        {
            _portableCandidates = await Task.Run(() => WorkspaceToolsService.FindPortable(picker.FolderName)
                .Where(candidate => ShellUninstallContextMenuService.FindMatchingApps(candidate.Path, inventory).Count == 0)
                .ToArray());
        }
        finally { _workspaceBusy = false; ScheduleState(); }
    }

    private async Task ReviewPortableWorkspaceAsync(int index)
    {
        _apps.RequireMaintenanceIdle();
        if (CurrentWebPage != "control" || _workspaceBusy || index < 0 || index >= _portableCandidates.Length)
            throw new InvalidOperationException("Select a discovered executable first.");
        await _apps.PromptUninstallFromExecutableAsync(_portableCandidates[index].Path);
    }

    private async Task ExportWorkspaceWingetAsync()
    {
        _apps.RequireMaintenanceIdle();
        if (CurrentWebPage != "control" || _workspaceBusy) return;
        var dialog = new SaveFileDialog { Filter = "WinGet JSON (*.json)|*.json", DefaultExt = ".json", AddExtension = true,
            FileName = "Uninstaller77-WinGet.json" };
        if (dialog.ShowDialog(this) != true) return;
        _workspaceBusy = true;
        ScheduleState();
        var temporary = Path.Combine(Path.GetTempPath(), "u77-winget-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            await WorkspaceToolsService.ExportWingetAsync(temporary);
            // Validate the exported format before replacing the explicitly chosen file.
            _ = WorkspaceToolsService.ReadWingetIds(temporary);
            File.Copy(temporary, dialog.FileName, true);
            _apps.SetWebNotice(_main.LanguageCode == "ar" ? "تم تصدير قائمة WinGet." : "WinGet list exported.");
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            finally { _workspaceBusy = false; ScheduleState(); }
        }
    }

    private Task ReadWorkspaceWingetAsync()
    {
        _apps.RequireMaintenanceIdle();
        if (CurrentWebPage != "control" || _workspaceBusy) return Task.CompletedTask;
        var dialog = new OpenFileDialog { Filter = "WinGet JSON (*.json)|*.json", CheckFileExists = true };
        if (dialog.ShowDialog(this) == true) _restorePackageIds = WorkspaceToolsService.ReadWingetIds(dialog.FileName);
        return Task.CompletedTask;
    }

    private void InstallWorkspaceWinget(string id)
    {
        _apps.RequireMaintenanceIdle();
        if (CurrentWebPage != "control" || !_restorePackageIds.Contains(id, StringComparer.Ordinal))
            throw new InvalidOperationException("Select a package from the imported list.");
        WorkspaceToolsService.InstallWinget(id);
        _apps.SetWebNotice(_main.LanguageCode == "ar" ? "بدأ WinGet الطلب. تحقق من نتيجته في نافذته." : "WinGet was started. Check its window for the result.");
    }
}
