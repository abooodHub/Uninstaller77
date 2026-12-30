using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace WinUninstaller.Services;

/// <summary>Pick a desktop window without sending input to the target.</summary>
internal sealed class WindowTargetPicker : Window
{
    private NativePoint _point;
    private WindowTargetPicker(bool arabic)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = new SolidColorBrush(Color.FromArgb(8, 0, 0, 0));
        ShowInTaskbar = false;
        Topmost = true;
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;
        Cursor = Cursors.Cross;
        var text = new TextBlock
        {
            Text = arabic ? "انقر نافذة البرنامج المطلوب · Esc للإلغاء" : "Click the program window · Esc to cancel",
            Foreground = Brushes.White, FontSize = 16, TextWrapping = TextWrapping.Wrap
        };
        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(35, 39, 48)), Padding = new Thickness(18, 10, 18, 10),
            CornerRadius = new CornerRadius(8), HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 24, 0, 0),
            FlowDirection = arabic ? FlowDirection.RightToLeft : FlowDirection.LeftToRight, Child = text
        };
        PreviewMouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (GetCursorPos(out _point)) DialogResult = true;
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; DialogResult = false; }
        };
        Deactivated += (_, _) => { if (IsVisible) Close(); };
    }

    internal static string? Pick(bool arabic)
    {
        var picker = new WindowTargetPicker(arabic);
        if (picker.ShowDialog() != true) return null;
        // The overlay has closed before hit testing, so it cannot be selected.
        var window = WindowFromPoint(picker._point);
        if (window == IntPtr.Zero) return null;
        var root = GetAncestor(window, 2); // GA_ROOT
        if (root == IntPtr.Zero || GetWindowThreadProcessId(root, out var pid) == 0 || pid == 0 || pid == Environment.ProcessId)
            return null;
        try
        {
            using var process = Process.GetProcessById(checked((int)pid));
            var path = process.MainModule?.FileName;
            return path is not null && Path.IsPathFullyQualified(path) &&
                Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path) ? path : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or
            ArgumentException or NotSupportedException or System.Security.SecurityException or IOException or UnauthorizedAccessException)
        { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }
    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr WindowFromPoint(NativePoint point);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
}
