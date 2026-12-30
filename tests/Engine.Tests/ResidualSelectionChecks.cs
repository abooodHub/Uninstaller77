using WinUninstaller.Models;
using WinUninstaller.Services;

internal static class ResidualSelectionChecks
{
    internal static int Run()
    {
        var normal = new ResidualItem { CanClean = true };
        var personal = new ResidualItem { CanClean = true, CanSelectInBulk = false, IsSelected = true };
        var protectedItem = new ResidualItem { CanClean = false };
        ResidualItem[] items = [normal, personal, protectedItem];
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            Console.WriteLine("PASS " + message);
        }
        ResidualSelectionPolicy.SetBulkSelection(items, true);
        Check(normal.IsSelected && personal.IsSelected && !protectedItem.IsSelected,
            "Bulk selection preserves explicit personal selection and excludes protected items.");
        ResidualSelectionPolicy.SetBulkSelection(items, false);
        Check(!normal.IsSelected && personal.IsSelected && !protectedItem.IsSelected,
            "Clearing bulk selection preserves individually selected personal data.");
        personal.IsSelected = false;
        ResidualSelectionPolicy.SetBulkSelection(items, true);
        Check(normal.IsSelected && !personal.IsSelected && !protectedItem.IsSelected,
            "Bulk selection never selects personal data.");
        return 0;
    }
}
