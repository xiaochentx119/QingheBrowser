using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Qinghe.Core;

/// <summary>Tiny rolling file logger. Memory-first: never buffers more than one line.</summary>
internal static class Log
{
    private static readonly object Gate = new();
    private static bool _primaryFailed;
    private static string _activeFile;

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message) => Write("ERROR", message);

    public static void Error(string message, Exception ex)
    {
        Write("ERROR", message + " :: " + ex);
    }

    public static void Crash(Exception ex)
    {
        if (ex == null) return;
        Write("FATAL", ex.ToString());
        // Last resort: a file next to the executable, which is always writable in
        // portable mode and normally writable after an install.
        try
        {
            File.AppendAllText(
                Path.Combine(AppContext.BaseDirectory, "startup-error.log"),
                DateTime.Now.ToString("s") + " " + ex + "\r\n\r\n",
                new UTF8Encoding(false));
        }
        catch { }
    }

    private static void Write(string level, string message)
    {
        lock (Gate)
        {
            var line = string.Format(
                "{0:yyyy-MM-dd HH:mm:ss.fff} [{1}] [T{2}] {3}\r\n",
                DateTime.Now, level, Environment.CurrentManagedThreadId, message);

            foreach (var candidate in Candidates())
            {
                try
                {
                    var dir = Path.GetDirectoryName(candidate);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    RotateIfNeeded(candidate);
                    File.AppendAllText(candidate, line, new UTF8Encoding(false));
                    _activeFile = candidate;
                    return;
                }
                catch (Exception ex)
                {
                    // v5: actually remember that the primary location is unusable so we stop
                    // retrying it (v4 declared _primaryFailed but never assigned it, so every
                    // log line retried the unwritable path first).
                    if (string.Equals(candidate, AppPaths.LogFile, StringComparison.OrdinalIgnoreCase))
                        _primaryFailed = true;
                    _ = ex;
                }
            }
        }
    }

    private static string[] Candidates()
    {
        if (_activeFile != null) return new[] { _activeFile };
        var list = new List<string>(2);
        if (!_primaryFailed) list.Add(AppPaths.LogFile);
        list.Add(AppPaths.FallbackLogFile);
        return list.ToArray();
    }

    private static void RotateIfNeeded(string file)
    {
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists || info.Length <= 1_500_000) return;
            var old = file + ".1";
            try { File.Delete(old); } catch { }
            File.Move(file, old);
        }
        catch { }
    }
}

/// <summary>Reads the memory footprint of this app including its WebView2 child processes.</summary>
internal static class MemoryMeter
{
    private static long _lastTreeBytes;
    private static DateTime _lastTreeAt = DateTime.MinValue;
    private static readonly object Gate = new();

    public static long ManagedBytes => GC.GetTotalMemory(false);

    /// <summary>Working set of the browser process tree (cached for 5s: enumeration is not free).</summary>
    public static long TreeBytes()
    {
        lock (Gate)
        {
            if ((DateTime.UtcNow - _lastTreeAt).TotalSeconds < 5)
                return _lastTreeBytes;

            _lastTreeAt = DateTime.UtcNow;
            try
            {
                _lastTreeBytes = ProcessTree.WorkingSetOf(Environment.ProcessId);
            }
            catch
            {
                _lastTreeBytes = Environment.WorkingSet;
            }
            return _lastTreeBytes;
        }
    }

    public static void Invalidate()
    {
        lock (Gate) { _lastTreeAt = DateTime.MinValue; }
    }

    public static string Format(long bytes)
    {
        if (bytes <= 0) return "0 MB";
        double mb = bytes / 1048576.0;
        if (mb < 1) return (bytes / 1024.0).ToString("0") + " KB";
        if (mb < 100) return mb.ToString("0.0") + " MB";
        return mb.ToString("0") + " MB";
    }
}

/// <summary>Win32 toolhelp based parent/child walk. ~0.2 ms for a normal process table.</summary>
internal static class ProcessTree
{
    private const uint TH32CS_SNAPPROCESS = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_MEMORY_COUNTERS_EX
    {
        public uint cb;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage;
        public UIntPtr QuotaPagedPoolUsage;
        public UIntPtr QuotaPeakNonPagedPoolUsage;
        public UIntPtr QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage;
        public UIntPtr PeakPagefileUsage;
        public UIntPtr PrivateUsage;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool GetProcessMemoryInfo(IntPtr process, ref PROCESS_MEMORY_COUNTERS_EX counters, uint size);

    public static long WorkingSetOf(int rootPid)
    {
        var children = new Dictionary<uint, List<uint>>(128);
        var names = new Dictionary<uint, string>(128);
        int count = 0;

        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1))
            return Environment.WorkingSet;

        try
        {
            var entry = new PROCESSENTRY32W();
            entry.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32W));
            if (Process32FirstW(snap, ref entry))
            {
                do
                {
                    count++;
                    var pid = entry.th32ProcessID;
                    var parent = entry.th32ParentProcessID;
                    names[pid] = entry.szExeFile ?? string.Empty;
                    if (!children.TryGetValue(parent, out var list))
                    {
                        list = new List<uint>(4);
                        children[parent] = list;
                    }
                    list.Add(pid);
                }
                while (Process32NextW(snap, ref entry));
            }
        }
        finally
        {
            CloseHandle(snap);
        }

        if (count == 0) return Environment.WorkingSet;

        long total = 0;
        var stack = new Stack<uint>();
        var seen = new HashSet<uint>();
        stack.Push((uint)rootPid);

        while (stack.Count > 0)
        {
            var pid = stack.Pop();
            if (!seen.Add(pid)) continue;

            if (names.TryGetValue(pid, out var exe))
            {
                bool interesting =
                    pid == (uint)rootPid ||
                    exe.IndexOf("msedgewebview2", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    exe.IndexOf("QingheBrowser", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    exe.IndexOf("WebView2", StringComparison.OrdinalIgnoreCase) >= 0;

                if (interesting)
                    total += PrivateBytes(pid);
            }

            if (children.TryGetValue(pid, out var kids))
            {
                for (int i = 0; i < kids.Count; i++)
                {
                    var kid = kids[i];
                    if (!seen.Contains(kid)) stack.Push(kid);
                }
            }
        }

        return total > 0 ? total : Environment.WorkingSet;
    }

    private static long PrivateBytes(uint pid)
    {
        IntPtr handle = OpenProcess(0x0400 | 0x0010, false, pid); // QUERY_INFORMATION | VM_READ
        if (handle == IntPtr.Zero) return 0;
        try
        {
            var counters = new PROCESS_MEMORY_COUNTERS_EX();
            counters.cb = (uint)Marshal.SizeOf(counters);
            // Private bytes: matches how Chrome's own task manager and Task Manager's
            // "submit size" report browser memory, and avoids counting shared DLL pages
            // once per process.
            if (GetProcessMemoryInfo(handle, ref counters, counters.cb))
                return (long)counters.PrivateUsage.ToUInt64();
            return 0;
        }
        finally { CloseHandle(handle); }
    }
}
