using Microsoft.Win32;

namespace WinUninstaller.Services;

internal sealed record RegistryRegistrationSnapshot(
    bool Exists,
    bool HasValues,
    bool HasSubKeys,
    string DisplayName = "",
    string Publisher = "",
    string Version = "",
    string InstallLocation = "",
    string UninstallString = "",
    string QuietUninstallString = "",
    bool WindowsInstaller = false,
    long? LastWrite = null);

internal interface IUninstallRegistrationProvider
{
    RegistryRegistrationSnapshot Read(RegistryHive hive, RegistryView view, string subKeyPath);
}

internal sealed class WindowsUninstallRegistrationProvider : IUninstallRegistrationProvider
{
    public RegistryRegistrationSnapshot Read(RegistryHive hive, RegistryView view, string subKeyPath)
    {
        using var root = RegistryKey.OpenBaseKey(hive, view);
        using var key = root.OpenSubKey(subKeyPath, writable: false);
        if (key is null) return new(false, false, false);

        var values = key.GetValueNames();
        string ReadString(string name) => key.GetValue(name) as string ?? "";
        return new(true, values.Length != 0, key.SubKeyCount != 0,
            ReadString("DisplayName"), ReadString("Publisher"), ReadString("DisplayVersion"),
            ReadString("InstallLocation"), ReadString("UninstallString"), ReadString("QuietUninstallString"),
            key.GetValue("WindowsInstaller") is 1 or 1L,
            UninstallRegistration.ReadLastWrite(key.Handle));
    }
}
