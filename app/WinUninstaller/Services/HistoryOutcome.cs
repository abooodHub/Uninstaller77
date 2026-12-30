namespace WinUninstaller.Services;

public static class HistoryOutcome
{
    public static string Normalize(bool success, string? recorded)
    {
        if (success) return recorded switch
        {
            "ForcedRegistration" => "ForcedRegistration",
            null or "" or "Succeeded" => "Succeeded",
            _ => "NeedsAttention"
        };
        return recorded switch
        {
            "Failed" or "Partial" or "Cancelled" or "NotStarted" or "NotInstalled" or "NeedsAttention" or "FilesQuarantined" or "FilesRestored" or "FilesDeleted" or "FileDeletionIncomplete" or "QueueProtection" => recorded,
            null or "" => "LegacyUnverified",
            _ => "NeedsAttention"
        };
    }
}
