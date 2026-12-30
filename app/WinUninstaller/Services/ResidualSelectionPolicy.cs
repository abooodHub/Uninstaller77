using WinUninstaller.Models;

namespace WinUninstaller.Services;

internal static class ResidualSelectionPolicy
{
    internal static void SetBulkSelection(IEnumerable<ResidualItem> items, bool selected)
    {
        foreach (var item in items)
            if (item.CanClean && item.CanSelectInBulk) item.IsSelected = selected;
    }
}
