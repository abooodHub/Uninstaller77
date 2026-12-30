using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WinUninstaller.Services;

/// <summary>
/// Waits for a launched uninstaller and any descendants observed while it is alive.
/// A timeout is uncertainty; this class never terminates a process.
/// </summary>
internal static class ProcessTreeCompletionTracker
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    // A PID is reusable. Keep the lifetime captured with the Process handle so a
    // later process using the same PID can never be adopted into this tree.
    internal readonly record struct ProcessLifetime(DateTimeOffset StartedAt);

    internal static bool IsSameLifetime(ProcessLifetime observed, ProcessLifetime current) =>
        observed.StartedAt == current.StartedAt;

    private sealed record ObservedProcess(Process Process, ProcessLifetime Lifetime);

    public static async Task<bool> WaitForCompletionAsync(
        Process root,
        IProgress<string>? progress,
        TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        var observed = new Dictionary<int, ObservedProcess>();
        try
        {
            var rootExit = root.WaitForExitAsync();
            var childWaitReported = false;

            while (!rootExit.IsCompleted)
            {
                RememberDescendants(root.Id, observed, rootCanBeParent: true);
                if (watch.Elapsed >= timeout)
                    return false;

                try { await rootExit.WaitAsync(PollInterval); }
                catch (TimeoutException) when (!rootExit.IsFaulted) { /* Poll descendants again. */ }
            }

            await rootExit;

            while (true)
            {
                // Do not use the root PID as a parent after the original root
                // has exited: Windows may already have reused that PID.
                RememberDescendants(root.Id, observed, rootCanBeParent: false);
                var live = observed.Values.Where(observedProcess => IsAlive(observedProcess.Process)).ToArray();
                if (live.Length == 0)
                    return true;

                if (!childWaitReported)
                {
                    progress?.Report($"The uninstall launcher exited; waiting for {live.Length} related process(es) to finish...");
                    childWaitReported = true;
                }

                if (watch.Elapsed >= timeout)
                    return false;

                await Task.Delay(PollInterval);
            }
        }
        finally
        {
            foreach (var observedProcess in observed.Values) observedProcess.Process.Dispose();
        }
    }

    private static void RememberDescendants(int rootId, Dictionary<int, ObservedProcess> observed, bool rootCanBeParent)
    {
        Dictionary<int, int> parents;
        try { parents = ReadProcessParents(); }
        catch { return; }

        var ancestors = new HashSet<int>(observed.Keys);
        if (rootCanBeParent) ancestors.Add(rootId);
        bool changed;
        do
        {
            changed = false;
            foreach (var pair in parents)
            {
                if (!ancestors.Contains(pair.Value) || ancestors.Contains(pair.Key))
                    continue;

                ancestors.Add(pair.Key);
                changed = true;
                try
                {
                    using var current = Process.GetProcessById(pair.Key);
                    if (!TryGetLifetime(current, out var lifetime))
                    {
                        ancestors.Remove(pair.Key);
                        continue;
                    }
                    if (observed.TryGetValue(pair.Key, out var previous))
                    {
                        // The original handle remains authoritative. Never
                        // replace it with a new process that reused the PID.
                        if (!IsSameLifetime(previous.Lifetime, lifetime)) ancestors.Remove(pair.Key);
                        continue;
                    }

                    observed[pair.Key] = new(Process.GetProcessById(pair.Key), lifetime);
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
            }
        } while (changed);
    }

    private static bool TryGetLifetime(Process process, out ProcessLifetime lifetime)
    {
        try
        {
            lifetime = new(process.StartTime.ToUniversalTime());
            return true;
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        lifetime = default;
        return false;
    }

    private static bool IsAlive(Process process)
    {
        try { return !process.HasExited; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private static Dictionary<int, int> ReadProcessParents()
    {
        const uint Th32csSnapProcess = 0x00000002;
        using var snapshot = new SafeSnapshot(CreateToolhelp32Snapshot(Th32csSnapProcess, 0));
        if (snapshot.IsInvalid)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

        var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
        var result = new Dictionary<int, int>();
        if (!Process32First(snapshot, ref entry))
            return result;

        do
        {
            result[(int)entry.ProcessId] = (int)entry.ParentProcessId;
            entry.Size = (uint)Marshal.SizeOf<ProcessEntry32>();
        } while (Process32Next(snapshot, ref entry));

        return result;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int BasePriority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string? ExecutableFile;
    }

    private sealed class SafeSnapshot(IntPtr handle) : SafeHandle(handle, true)
    {
        public override bool IsInvalid => handle == IntPtr.Zero || handle == new IntPtr(-1);
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(SafeSnapshot snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(SafeSnapshot snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
