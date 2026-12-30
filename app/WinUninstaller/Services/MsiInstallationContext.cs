using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using WinUninstaller.Models;

namespace WinUninstaller.Services;

internal static class MsiInstallationContext
{
    private const uint UserManaged = 1;
    private const uint UserUnmanaged = 2;
    private const uint Machine = 4;
    private const uint UnknownProduct = 1605;

    internal static VerificationStatus VerifyProductAbsent(string? productCode)
    {
        if (!Guid.TryParseExact(productCode, "B", out var product)) return VerificationStatus.Unknown;
        var code = product.ToString("B").ToUpperInvariant();
        var state = new StringBuilder(16);
        var unknown = false;
        foreach (var context in new[] { Machine, UserManaged, UserUnmanaged })
        {
            uint length = (uint)state.Capacity;
            state.Clear();
            var status = GetProductInfo(code, null, context, "State", state, ref length);
            if (status == 0) return VerificationStatus.StillPresent;
            if (status != UnknownProduct) unknown = true;
        }
        return unknown ? VerificationStatus.Unknown : VerificationStatus.VerifiedRemoved;
    }

    // Query Windows Installer's cached package path without opening an MSI package or initiating maintenance.
    internal static string? MissingLocalPackage(InstalledApp app, RegisteredUninstallCommand.LaunchCommand command)
    {
        if (!command.IsMsi || !UninstallBroker.IsRegistrationPath(app.RegistryKeyPath) ||
            !Guid.TryParseExact(app.RegistryKeyPath.AsSpan(app.RegistryKeyPath.LastIndexOf('\\') + 1), "B", out var registered) ||
            !Guid.TryParseExact(RegisteredUninstallCommand.MsiProductOperand(command.Arguments), "B", out var product) || registered != product)
            return null;
        var buffer = new StringBuilder(4096);
        var code = product.ToString("B").ToUpperInvariant();
        string? missing = null;
        foreach (var context in new[] { Machine, UserManaged, UserUnmanaged })
        {
            uint length = (uint)buffer.Capacity;
            buffer.Clear();
            var status = GetProductInfo(code, null, context, "LocalPackage", buffer, ref length);
            if (status == UnknownProduct) continue;
            // An unavailable context can hide another installation of the same MSI product.
            if (status != 0 || missing is not null) return null;
            var path = buffer.ToString();
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            try { _ = File.GetAttributes(path); return null; }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { missing = path; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
        return missing;
    }

    internal static bool IsExclusiveUnmanagedUserProduct(InstalledApp app, string? productCode)
    {
        var key = app.RegistryKeyPath.Split('\\').LastOrDefault();
        if (app.RegistryHive is not ("HKCU" or "HKLM") || !Guid.TryParseExact(key, "B", out var registeredProduct) ||
            !Guid.TryParseExact(productCode, "B", out var commandProduct) || registeredProduct != commandProduct)
            return false;

        var code = commandProduct.ToString("B").ToUpperInvariant();
        var state = new StringBuilder(16);
        uint length = (uint)state.Capacity;
        // The display registration can be in HKLM even for an unmanaged user MSI.
        // State 5 means installed. A conflicting context or failed query retains the elevation path.
        return GetProductInfo(code, null, UserUnmanaged, "State", state, ref length) == 0 && state.ToString() == "5" &&
            IsAbsent(code, UserManaged) && IsAbsent(code, Machine) &&
            IsProductElevated(code, out var elevated) == 0 && !elevated;
    }

    private static bool IsAbsent(string code, uint context)
    {
        uint length = 0;
        return GetProductInfo(code, null, context, "State", null, ref length) == UnknownProduct;
    }

    [DllImport("msi.dll", EntryPoint = "MsiGetProductInfoExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1838:Avoid StringBuilder parameters for P/Invokes",
        Justification = "MsiGetProductInfoExW uses a caller-sized mutable UTF-16 buffer and its returned length; this bounded buffer is part of the verified MSI context check.")]
    private static extern uint GetProductInfo(string productCode, string? userSid, uint context, string property,
        StringBuilder? value, ref uint length);

    [DllImport("msi.dll", EntryPoint = "MsiIsProductElevatedW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint IsProductElevated(string productCode, [MarshalAs(UnmanagedType.Bool)] out bool elevated);
}
