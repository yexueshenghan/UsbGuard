using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using UsbGuard.Models;
using UsbGuard.Native;

namespace UsbGuard.Services
{
    public class LockDetectorService
    {
        private static readonly HashSet<string> CriticalProcessNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "system", "smss", "csrss", "wininit", "services", "lsass", "lsm",
            "winlogon", "dwm", "fontdrvhost", "svchost", "sihost", "taskhostw",
            "runtimebroker", "searchindexer", "msmpeng", "audiodg", "spoolsv"
        };

        private static int _cachedFileObjectTypeIndex = -1;
        private static readonly object _typeIndexLock = new object();

        public static bool IsProcessElevated()
        {
            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    WindowsPrincipal principal = new WindowsPrincipal(identity);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        public ScanResult ScanPartitions(List<UsbPartitionInfo> partitions)
        {
            Stopwatch sw = Stopwatch.StartNew();
            ScanResult result = new ScanResult();
            result.IsElevated = IsProcessElevated();

            if (partitions == null || partitions.Count == 0)
            {
                sw.Stop();
                result.ElapsedMilliseconds = sw.ElapsedMilliseconds;
                return result;
            }

            NativeMethods.EnableDebugPrivilege();

            // Build lookup maps for target drives
            List<TargetPartitionMatcher> matchers = new List<TargetPartitionMatcher>();
            for (int i = 0; i < partitions.Count; i++)
            {
                UsbPartitionInfo p = partitions[i];
                string ntPath = string.IsNullOrEmpty(p.NtDevicePath)
                    ? UsbDriveService.QueryNtDevicePath(p.DriveLetter)
                    : p.NtDevicePath;
                matchers.Add(new TargetPartitionMatcher(p.DriveLetter, ntPath));
            }

            Dictionary<int, ProcessLockAccumulator> accumulators = new Dictionary<int, ProcessLockAccumulator>();
            int currentPid = Process.GetCurrentProcess().Id;

            // 1. Scan open File Explorer windows via Shell.Application COM
            ScanExplorerWindows(matchers, accumulators);

            // 2. Scan running processes for executable & loaded DLL modules on target partitions
            ScanProcessExecutablesAndModules(matchers, accumulators, currentPid);

            // 3. Scan kernel handle table via NtQuerySystemInformation(SystemExtendedHandleInformation)
            int totalInspected;
            int accessDenied;
            int timedOut;
            ScanSystemHandles(matchers, accumulators, currentPid, out totalInspected, out accessDenied, out timedOut);

            result.TotalHandlesInspected = totalInspected;
            result.AccessDeniedProcesses = accessDenied;
            result.TimedOutHandles = timedOut;

            // 4. Materialize and enrich OccupyingProcessInfo list
            foreach (KeyValuePair<int, ProcessLockAccumulator> kv in accumulators)
            {
                if (kv.Value.Items.Count == 0) continue;

                OccupyingProcessInfo info = BuildProcessInfo(kv.Key, kv.Value);
                if (info != null)
                {
                    result.Processes.Add(info);
                }
            }

            // Sort: normal user apps first, then explorer, then system-critical; within same group by lock count desc
            result.Processes.Sort(delegate(OccupyingProcessInfo a, OccupyingProcessInfo b)
            {
                int rankA = a.IsSystemCritical ? 2 : (a.IsExplorer ? 1 : 0);
                int rankB = b.IsSystemCritical ? 2 : (b.IsExplorer ? 1 : 0);
                if (rankA != rankB) return rankA.CompareTo(rankB);
                int countCmp = b.Locks.Count.CompareTo(a.Locks.Count);
                if (countCmp != 0) return countCmp;
                return string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
            });

            sw.Stop();
            result.ElapsedMilliseconds = sw.ElapsedMilliseconds;
            return result;
        }

        private static void ScanExplorerWindows(
            List<TargetPartitionMatcher> matchers,
            Dictionary<int, ProcessLockAccumulator> accumulators)
        {
            object shellApp = null;
            object windows = null;
            try
            {
                Type shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType == null) return;

                shellApp = Activator.CreateInstance(shellType);
                if (shellApp == null) return;

                windows = shellType.InvokeMember("Windows", System.Reflection.BindingFlags.InvokeMethod, null, shellApp, null);
                if (windows == null) return;

                int count = Convert.ToInt32(windows.GetType().InvokeMember(
                    "Count", System.Reflection.BindingFlags.GetProperty, null, windows, null));

                int explorerPid = FindExplorerPid();

                for (int i = 0; i < count; i++)
                {
                    object item = null;
                    try
                    {
                        item = windows.GetType().InvokeMember(
                            "Item", System.Reflection.BindingFlags.InvokeMethod, null, windows, new object[] { i });
                        if (item == null) continue;

                        string locationUrl = Convert.ToString(item.GetType().InvokeMember(
                            "LocationURL", System.Reflection.BindingFlags.GetProperty, null, item, null));

                        if (string.IsNullOrEmpty(locationUrl)) continue;
                        if (!locationUrl.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) continue;

                        Uri uri;
                        if (!Uri.TryCreate(locationUrl, UriKind.Absolute, out uri)) continue;
                        string localPath = uri.LocalPath;

                        string matchedDrive;
                        string normalized;
                        if (TryMatchPath(localPath, matchers, out matchedDrive, out normalized))
                        {
                            int pid = explorerPid;
                            if (pid <= 0) pid = FindExplorerPid();
                            if (pid > 0)
                            {
                                AddLock(accumulators, pid, LockCategory.ExplorerWindow, matchedDrive, normalized);
                            }
                        }
                    }
                    catch
                    {
                        // Ignore individual shell window errors
                    }
                    finally
                    {
                        if (item != null && Marshal.IsComObject(item)) Marshal.ReleaseComObject(item);
                    }
                }
            }
            catch
            {
                // Shell COM unavailable
            }
            finally
            {
                if (windows != null && Marshal.IsComObject(windows)) Marshal.ReleaseComObject(windows);
                if (shellApp != null && Marshal.IsComObject(shellApp)) Marshal.ReleaseComObject(shellApp);
            }
        }

        private static int FindExplorerPid()
        {
            try
            {
                Process[] procs = Process.GetProcessesByName("explorer");
                if (procs != null && procs.Length > 0)
                {
                    int pid = procs[0].Id;
                    for (int i = 0; i < procs.Length; i++) procs[i].Dispose();
                    return pid;
                }
            }
            catch { }
            return 0;
        }

        private static void ScanProcessExecutablesAndModules(
            List<TargetPartitionMatcher> matchers,
            Dictionary<int, ProcessLockAccumulator> accumulators,
            int currentPid)
        {
            Process[] allProcs;
            try
            {
                allProcs = Process.GetProcesses();
            }
            catch
            {
                return;
            }

            for (int i = 0; i < allProcs.Length; i++)
            {
                Process proc = allProcs[i];
                try
                {
                    int pid = proc.Id;
                    if (pid <= 4 || pid == currentPid) continue;

                    string exePath = QueryProcessExePath(pid);
                    if (!string.IsNullOrEmpty(exePath))
                    {
                        string matchedDrive;
                        string normalized;
                        if (TryMatchPath(exePath, matchers, out matchedDrive, out normalized))
                        {
                            AddLock(accumulators, pid, LockCategory.RunningExecutable, matchedDrive, normalized);
                        }
                    }

                    // Scan loaded DLL/EXE modules
                    IntPtr snap = NativeMethods.CreateToolhelp32Snapshot(
                        NativeMethods.TH32CS_SNAPMODULE | NativeMethods.TH32CS_SNAPMODULE32,
                        (uint)pid);

                    if (snap != NativeMethods.INVALID_HANDLE_VALUE && snap != IntPtr.Zero)
                    {
                        try
                        {
                            NativeMethods.MODULEENTRY32W me = new NativeMethods.MODULEENTRY32W();
                            me.dwSize = (uint)Marshal.SizeOf(typeof(NativeMethods.MODULEENTRY32W));

                            if (NativeMethods.Module32FirstW(snap, ref me))
                            {
                                do
                                {
                                    string modPath = me.szExePath;
                                    if (!string.IsNullOrEmpty(modPath))
                                    {
                                        string matchedDrive;
                                        string normalized;
                                        if (TryMatchPath(modPath, matchers, out matchedDrive, out normalized))
                                        {
                                            LockCategory cat = string.Equals(modPath, exePath, StringComparison.OrdinalIgnoreCase)
                                                ? LockCategory.RunningExecutable
                                                : LockCategory.LoadedModule;
                                            AddLock(accumulators, pid, cat, matchedDrive, normalized);
                                        }
                                    }
                                    me.dwSize = (uint)Marshal.SizeOf(typeof(NativeMethods.MODULEENTRY32W));
                                } while (NativeMethods.Module32NextW(snap, ref me));
                            }
                        }
                        finally
                        {
                            NativeMethods.CloseHandle(snap);
                        }
                    }
                }
                catch
                {
                    // Skip exited or inaccessible process
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }

        private static void ScanSystemHandles(
            List<TargetPartitionMatcher> matchers,
            Dictionary<int, ProcessLockAccumulator> accumulators,
            int currentPid,
            out int totalInspected,
            out int accessDeniedProcesses,
            out int timedOutHandles)
        {
            totalInspected = 0;
            accessDeniedProcesses = 0;
            timedOutHandles = 0;

            int fileTypeIndex = GetFileObjectTypeIndex();

            int bufferSize = 2 * 1024 * 1024;
            IntPtr buffer = Marshal.AllocHGlobal(bufferSize);

            try
            {
                int returnLength = 0;
                uint status;
                int attempts = 0;

                while (true)
                {
                    status = NativeMethods.NtQuerySystemInformation(
                        NativeMethods.SystemExtendedHandleInformation,
                        buffer,
                        bufferSize,
                        out returnLength);

                    if (status == NativeMethods.STATUS_SUCCESS)
                    {
                        break;
                    }

                    if (status == NativeMethods.STATUS_INFO_LENGTH_MISMATCH && attempts < 12)
                    {
                        attempts++;
                        Marshal.FreeHGlobal(buffer);
                        bufferSize = returnLength > bufferSize
                            ? returnLength + 512 * 1024
                            : bufferSize * 2;
                        buffer = Marshal.AllocHGlobal(bufferSize);
                        continue;
                    }

                    return;
                }

                // Header of SYSTEM_HANDLE_INFORMATION_EX:
                // ULONG_PTR NumberOfHandles;
                // ULONG_PTR Reserved;
                // SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX Handles[1];
                long handleCount = IntPtr.Size == 8
                    ? Marshal.ReadInt64(buffer, 0)
                    : Marshal.ReadInt32(buffer, 0);

                int entryOffset = IntPtr.Size * 2;
                int entrySize = Marshal.SizeOf(typeof(NativeMethods.SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX));

                // Group candidate File handles by PID first (super fast in-memory pass)
                Dictionary<int, List<CandidateHandle>> handlesByPid = new Dictionary<int, List<CandidateHandle>>();

                for (long i = 0; i < handleCount; i++)
                {
                    IntPtr entryPtr = new IntPtr(buffer.ToInt64() + entryOffset + i * entrySize);
                    NativeMethods.SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX entry =
                        (NativeMethods.SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX)Marshal.PtrToStructure(
                            entryPtr, typeof(NativeMethods.SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX));

                    if (fileTypeIndex >= 0 && entry.ObjectTypeIndex != fileTypeIndex)
                    {
                        continue;
                    }

                    int pid = unchecked((int)entry.UniqueProcessId.ToUInt64());
                    if (pid <= 4 || pid == currentPid)
                    {
                        continue;
                    }

                    List<CandidateHandle> list;
                    if (!handlesByPid.TryGetValue(pid, out list))
                    {
                        list = new List<CandidateHandle>();
                        handlesByPid[pid] = list;
                    }
                    list.Add(new CandidateHandle { HandleValue = new IntPtr(unchecked((long)entry.HandleValue.ToUInt64())) });
                }

                IntPtr currentProcessHandle = NativeMethods.GetCurrentProcess();

                using (TimeoutHandlePathResolver resolver = new TimeoutHandlePathResolver(40))
                {
                    foreach (KeyValuePair<int, List<CandidateHandle>> kv in handlesByPid)
                    {
                        int pid = kv.Key;
                        List<CandidateHandle> candList = kv.Value;

                        IntPtr hProc = NativeMethods.OpenProcess(
                            NativeMethods.PROCESS_DUP_HANDLE | NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION,
                            false,
                            pid);

                        if (hProc == IntPtr.Zero)
                        {
                            accessDeniedProcesses++;
                            continue;
                        }

                        try
                        {
                            for (int h = 0; h < candList.Count; h++)
                            {
                                totalInspected++;
                                IntPtr dupHandle;
                                if (!NativeMethods.DuplicateHandle(
                                    hProc,
                                    candList[h].HandleValue,
                                    currentProcessHandle,
                                    out dupHandle,
                                    0,
                                    false,
                                    NativeMethods.DUPLICATE_SAME_ACCESS))
                                {
                                    continue;
                                }

                                bool timedOutThis;
                                string resolvedPath = resolver.ResolveDiskPath(dupHandle, out timedOutThis);
                                if (timedOutThis)
                                {
                                    timedOutHandles++;
                                    // Do NOT close dupHandle on this thread if worker is still stuck inside kernel syscall
                                    continue;
                                }

                                NativeMethods.CloseHandle(dupHandle);

                                if (string.IsNullOrEmpty(resolvedPath)) continue;

                                string matchedDrive;
                                string normalized;
                                if (TryMatchPath(resolvedPath, matchers, out matchedDrive, out normalized))
                                {
                                    LockCategory cat = LockCategory.OpenFile;
                                    try
                                    {
                                        if (Directory.Exists(normalized))
                                        {
                                            cat = LockCategory.OpenDirectory;
                                        }
                                    }
                                    catch { }

                                    AddLock(accumulators, pid, cat, matchedDrive, normalized);
                                }
                            }
                        }
                        finally
                        {
                            NativeMethods.CloseHandle(hProc);
                        }
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private static int GetFileObjectTypeIndex()
        {
            lock (_typeIndexLock)
            {
                if (_cachedFileObjectTypeIndex >= 0)
                {
                    return _cachedFileObjectTypeIndex;
                }

                // Open a known file handle (NUL) in our own process and find its ObjectTypeIndex
                IntPtr hProbe = NativeMethods.CreateFileW(
                    "NUL",
                    NativeMethods.GENERIC_READ,
                    NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    NativeMethods.OPEN_EXISTING,
                    0,
                    IntPtr.Zero);

                if (hProbe == NativeMethods.INVALID_HANDLE_VALUE || hProbe == IntPtr.Zero)
                {
                    return -1;
                }

                try
                {
                    int myPid = Process.GetCurrentProcess().Id;
                    long probeVal = hProbe.ToInt64();

                    int bufferSize = 2 * 1024 * 1024;
                    IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
                    try
                    {
                        int returnLength = 0;
                        int attempts = 0;
                        while (attempts < 10)
                        {
                            uint status = NativeMethods.NtQuerySystemInformation(
                                NativeMethods.SystemExtendedHandleInformation,
                                buffer,
                                bufferSize,
                                out returnLength);

                            if (status == NativeMethods.STATUS_SUCCESS)
                            {
                                long handleCount = IntPtr.Size == 8
                                    ? Marshal.ReadInt64(buffer, 0)
                                    : Marshal.ReadInt32(buffer, 0);

                                int entryOffset = IntPtr.Size * 2;
                                int entrySize = Marshal.SizeOf(typeof(NativeMethods.SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX));

                                for (long i = 0; i < handleCount; i++)
                                {
                                    IntPtr entryPtr = new IntPtr(buffer.ToInt64() + entryOffset + i * entrySize);
                                    NativeMethods.SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX entry =
                                        (NativeMethods.SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX)Marshal.PtrToStructure(
                                            entryPtr, typeof(NativeMethods.SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX));

                                    int pid = unchecked((int)entry.UniqueProcessId.ToUInt64());
                                    if (pid == myPid && unchecked((long)entry.HandleValue.ToUInt64()) == probeVal)
                                    {
                                        _cachedFileObjectTypeIndex = entry.ObjectTypeIndex;
                                        return _cachedFileObjectTypeIndex;
                                    }
                                }
                                break;
                            }
                            else if (status == NativeMethods.STATUS_INFO_LENGTH_MISMATCH)
                            {
                                attempts++;
                                Marshal.FreeHGlobal(buffer);
                                bufferSize = returnLength > bufferSize ? returnLength + 256 * 1024 : bufferSize * 2;
                                buffer = Marshal.AllocHGlobal(bufferSize);
                            }
                            else
                            {
                                break;
                            }
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buffer);
                    }
                }
                finally
                {
                    NativeMethods.CloseHandle(hProbe);
                }

                return -1;
            }
        }

        private static bool TryMatchPath(
            string rawPath,
            List<TargetPartitionMatcher> matchers,
            out string matchedDriveLetter,
            out string normalizedPath)
        {
            matchedDriveLetter = null;
            normalizedPath = null;
            if (string.IsNullOrEmpty(rawPath)) return false;

            string cleaned = rawPath;
            if (cleaned.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                cleaned = cleaned.Substring(4);
            }

            for (int i = 0; i < matchers.Count; i++)
            {
                TargetPartitionMatcher m = matchers[i];

                // Case 1: Standard drive path "E:\" or "E:"
                if (cleaned.Length >= 2 &&
                    cleaned.StartsWith(m.DriveLetter, StringComparison.OrdinalIgnoreCase) &&
                    (cleaned.Length == 2 || cleaned[2] == '\\'))
                {
                    matchedDriveLetter = m.DriveLetter;
                    normalizedPath = cleaned.Length == 2 ? (m.DriveLetter + "\\") : cleaned;
                    return true;
                }

                // Case 2: NT device path "\Device\HarddiskVolume4\..."
                if (!string.IsNullOrEmpty(m.NtDevicePath) &&
                    cleaned.StartsWith(m.NtDevicePath, StringComparison.OrdinalIgnoreCase) &&
                    (cleaned.Length == m.NtDevicePath.Length || cleaned[m.NtDevicePath.Length] == '\\'))
                {
                    matchedDriveLetter = m.DriveLetter;
                    string suffix = cleaned.Substring(m.NtDevicePath.Length);
                    if (string.IsNullOrEmpty(suffix)) suffix = "\\";
                    normalizedPath = m.DriveLetter + suffix;
                    return true;
                }
            }

            return false;
        }

        private static void AddLock(
            Dictionary<int, ProcessLockAccumulator> accumulators,
            int pid,
            LockCategory category,
            string driveLetter,
            string path)
        {
            ProcessLockAccumulator acc;
            if (!accumulators.TryGetValue(pid, out acc))
            {
                acc = new ProcessLockAccumulator();
                accumulators[pid] = acc;
            }
            acc.Add(category, driveLetter, path);
        }

        private static OccupyingProcessInfo BuildProcessInfo(int pid, ProcessLockAccumulator acc)
        {
            string procName = "Unknown";
            string windowTitle = string.Empty;
            string exePath = QueryProcessExePath(pid);

            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    procName = p.ProcessName;
                    try { windowTitle = p.MainWindowTitle; } catch { }
                }
            }
            catch
            {
                // Process might have already exited during scan
                return null;
            }

            string displayName = procName;
            if (!string.IsNullOrEmpty(exePath))
            {
                try
                {
                    FileVersionInfo fvi = FileVersionInfo.GetVersionInfo(exePath);
                    if (!string.IsNullOrWhiteSpace(fvi.FileDescription))
                    {
                        displayName = fvi.FileDescription.Trim();
                    }
                }
                catch { }
            }

            bool isExplorer = string.Equals(procName, "explorer", StringComparison.OrdinalIgnoreCase);
            bool isCritical = CriticalProcessNames.Contains(procName);

            bool hasOnlyExplorerWindows = isExplorer;
            if (isExplorer)
            {
                for (int i = 0; i < acc.Items.Count; i++)
                {
                    if (acc.Items[i].Category != LockCategory.ExplorerWindow &&
                        acc.Items[i].Category != LockCategory.OpenDirectory)
                    {
                        hasOnlyExplorerWindows = false;
                        break;
                    }
                }
            }

            OccupyingProcessInfo info = new OccupyingProcessInfo
            {
                Pid = pid,
                ProcessName = procName,
                DisplayName = displayName,
                ExecutablePath = exePath,
                WindowTitle = windowTitle,
                IsExplorer = isExplorer,
                IsSystemCritical = isCritical,
                HasExplorerWindowsOnly = hasOnlyExplorerWindows,
                IsSelectedForKill = !isCritical,
                Icon = ExtractProcessIcon(exePath)
            };

            // Sort lock items by category priority then path
            acc.Items.Sort(delegate(LockItem a, LockItem b)
            {
                int c = a.Category.CompareTo(b.Category);
                if (c != 0) return c;
                return string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
            });

            for (int i = 0; i < acc.Items.Count; i++)
            {
                info.Locks.Add(acc.Items[i]);
            }

            return info;
        }

        private static string QueryProcessExePath(int pid)
        {
            IntPtr hProc = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero) return string.Empty;

            try
            {
                StringBuilder sb = new StringBuilder(1024);
                uint size = (uint)sb.Capacity;
                if (NativeMethods.QueryFullProcessImageNameW(hProc, 0, sb, ref size))
                {
                    return sb.ToString();
                }
            }
            finally
            {
                NativeMethods.CloseHandle(hProc);
            }
            return string.Empty;
        }

        private static ImageSource ExtractProcessIcon(string exePath)
        {
            if (string.IsNullOrEmpty(exePath)) return null;
            try
            {
                NativeMethods.SHFILEINFO shinfo = new NativeMethods.SHFILEINFO();
                IntPtr res = NativeMethods.SHGetFileInfoW(
                    exePath,
                    0,
                    ref shinfo,
                    (uint)Marshal.SizeOf(shinfo),
                    NativeMethods.SHGFI_ICON | NativeMethods.SHGFI_LARGEICON);

                if (res != IntPtr.Zero && shinfo.hIcon != IntPtr.Zero)
                {
                    try
                    {
                        BitmapSource bmp = Imaging.CreateBitmapSourceFromHIcon(
                            shinfo.hIcon,
                            Int32Rect.Empty,
                            BitmapSizeOptions.FromWidthAndHeight(32, 32));
                        bmp.Freeze();
                        return bmp;
                    }
                    finally
                    {
                        NativeMethods.DestroyIcon(shinfo.hIcon);
                    }
                }
            }
            catch { }
            return null;
        }

        private class TargetPartitionMatcher
        {
            public string DriveLetter;
            public string NtDevicePath;

            public TargetPartitionMatcher(string driveLetter, string ntDevicePath)
            {
                DriveLetter = driveLetter;
                NtDevicePath = ntDevicePath;
            }
        }

        private struct CandidateHandle
        {
            public IntPtr HandleValue;
        }

        private class ProcessLockAccumulator
        {
            private readonly HashSet<string> _seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly List<LockItem> Items = new List<LockItem>();

            public void Add(LockCategory category, string driveLetter, string path)
            {
                string key = ((int)category).ToString() + "|" + path;
                if (_seenKeys.Add(key))
                {
                    Items.Add(new LockItem
                    {
                        Category = category,
                        DriveLetter = driveLetter,
                        Path = path
                    });
                }
            }
        }

        /// <summary>
        /// Dedicated background-thread resolver with a strict per-handle timeout so that
        /// synchronous pipe / buggy driver handles can NEVER hang the application.
        /// </summary>
        private sealed class TimeoutHandlePathResolver : IDisposable
        {
            private readonly int _timeoutMs;
            private WorkerSlot _worker;

            public TimeoutHandlePathResolver(int timeoutMs)
            {
                _timeoutMs = timeoutMs;
                _worker = new WorkerSlot();
            }

            public string ResolveDiskPath(IntPtr dupHandle, out bool timedOut)
            {
                timedOut = false;
                if (_worker == null)
                {
                    _worker = new WorkerSlot();
                }

                string path;
                if (!_worker.TryResolve(dupHandle, _timeoutMs, out path))
                {
                    timedOut = true;
                    // Abandon the hung worker thread (it is a background thread) and start a clean one
                    _worker.Abandon();
                    _worker = new WorkerSlot();
                    return null;
                }

                return path;
            }

            public void Dispose()
            {
                if (_worker != null)
                {
                    _worker.Stop();
                    _worker = null;
                }
            }

            private sealed class WorkerSlot
            {
                private readonly AutoResetEvent _workReady = new AutoResetEvent(false);
                private readonly AutoResetEvent _workDone = new AutoResetEvent(false);
                private readonly Thread _thread;
                private volatile bool _stop;
                private IntPtr _currentHandle;
                private string _currentResult;

                public WorkerSlot()
                {
                    _thread = new Thread(RunLoop);
                    _thread.IsBackground = true;
                    _thread.Name = "UsbGuardHandleResolver";
                    _thread.Start();
                }

                public bool TryResolve(IntPtr handle, int timeoutMs, out string result)
                {
                    _currentHandle = handle;
                    _currentResult = null;
                    _workReady.Set();

                    if (_workDone.WaitOne(timeoutMs))
                    {
                        result = _currentResult;
                        return true;
                    }

                    result = null;
                    return false;
                }

                public void Abandon()
                {
                    _stop = true;
                }

                public void Stop()
                {
                    _stop = true;
                    _workReady.Set();
                }

                private void RunLoop()
                {
                    StringBuilder sb = new StringBuilder(1024);
                    while (true)
                    {
                        _workReady.WaitOne();
                        if (_stop) break;

                        IntPtr h = _currentHandle;
                        string resolved = null;

                        try
                        {
                            // Only inspect disk file/directory handles; skip pipes, consoles, sockets, etc.
                            uint fileType = NativeMethods.GetFileType(h);
                            if (fileType == NativeMethods.FILE_TYPE_DISK)
                            {
                                sb.Length = 0;
                                uint len = NativeMethods.GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, 0);
                                if (len > 0 && len < sb.Capacity)
                                {
                                    resolved = sb.ToString();
                                }
                                else
                                {
                                    resolved = QueryNtObjectName(h);
                                }
                            }
                        }
                        catch
                        {
                            resolved = null;
                        }

                        _currentResult = resolved;
                        _workDone.Set();
                    }
                }

                private static string QueryNtObjectName(IntPtr handle)
                {
                    int bufSize = 1024;
                    IntPtr buf = Marshal.AllocHGlobal(bufSize);
                    try
                    {
                        int retLen;
                        uint status = NativeMethods.NtQueryObject(
                            handle, NativeMethods.ObjectNameInformation, buf, bufSize, out retLen);

                        if (status == NativeMethods.STATUS_INFO_LENGTH_MISMATCH && retLen > 0 && retLen < 65536)
                        {
                            Marshal.FreeHGlobal(buf);
                            bufSize = retLen;
                            buf = Marshal.AllocHGlobal(bufSize);
                            status = NativeMethods.NtQueryObject(
                                handle, NativeMethods.ObjectNameInformation, buf, bufSize, out retLen);
                        }

                        if (status == NativeMethods.STATUS_SUCCESS)
                        {
                            NativeMethods.UNICODE_STRING us =
                                (NativeMethods.UNICODE_STRING)Marshal.PtrToStructure(
                                    buf, typeof(NativeMethods.UNICODE_STRING));
                            if (us.Length > 0 && us.Buffer != IntPtr.Zero)
                            {
                                return Marshal.PtrToStringUni(us.Buffer, us.Length / 2);
                            }
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buf);
                    }
                    return null;
                }
            }
        }
    }
}
