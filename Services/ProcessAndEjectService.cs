using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using UsbGuard.Models;
using UsbGuard.Native;

namespace UsbGuard.Services
{
    public class OneClickResult
    {
        public bool EjectSucceeded { get; set; }
        public int ExplorerWindowsClosed { get; set; }
        public int ProcessesTerminated { get; set; }
        public List<string> FailedTerminations { get; set; }
        public string SummaryMessage { get; set; }
        public string DetailMessage { get; set; }

        public OneClickResult()
        {
            FailedTerminations = new List<string>();
        }
    }

    public class ProcessAndEjectService
    {
        public int CloseExplorerWindowsForDrives(List<string> driveLetters)
        {
            if (driveLetters == null || driveLetters.Count == 0) return 0;

            int closedCount = 0;
            object shellApp = null;
            object windows = null;

            try
            {
                Type shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType == null) return 0;

                shellApp = Activator.CreateInstance(shellType);
                if (shellApp == null) return 0;

                windows = shellType.InvokeMember("Windows", System.Reflection.BindingFlags.InvokeMethod, null, shellApp, null);
                if (windows == null) return 0;

                int count = Convert.ToInt32(windows.GetType().InvokeMember(
                    "Count", System.Reflection.BindingFlags.GetProperty, null, windows, null));

                List<object> toClose = new List<object>();

                for (int i = 0; i < count; i++)
                {
                    object item = null;
                    bool keep = false;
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

                        for (int d = 0; d < driveLetters.Count; d++)
                        {
                            string dl = driveLetters[d];
                            if (localPath.StartsWith(dl, StringComparison.OrdinalIgnoreCase))
                            {
                                toClose.Add(item);
                                keep = true;
                                break;
                            }
                        }
                    }
                    catch { }
                    finally
                    {
                        if (!keep && item != null && Marshal.IsComObject(item))
                        {
                            Marshal.ReleaseComObject(item);
                        }
                    }
                }

                for (int i = 0; i < toClose.Count; i++)
                {
                    object win = toClose[i];
                    try
                    {
                        win.GetType().InvokeMember("Quit", System.Reflection.BindingFlags.InvokeMethod, null, win, null);
                        closedCount++;
                    }
                    catch { }
                    finally
                    {
                        if (Marshal.IsComObject(win)) Marshal.ReleaseComObject(win);
                    }
                }
            }
            catch { }
            finally
            {
                if (windows != null && Marshal.IsComObject(windows)) Marshal.ReleaseComObject(windows);
                if (shellApp != null && Marshal.IsComObject(shellApp)) Marshal.ReleaseComObject(shellApp);
            }

            return closedCount;
        }

        public OperationResult TerminateProcess(OccupyingProcessInfo proc, bool autoRestartExplorer)
        {
            if (proc == null) return OperationResult.Fail("无效的进程目标。");
            if (proc.Pid == Process.GetCurrentProcess().Id)
            {
                return OperationResult.Fail("不能结束本程序自身。");
            }

            NativeMethods.EnableDebugPrivilege();

            try
            {
                using (Process p = Process.GetProcessById(proc.Pid))
                {
                    p.Kill();
                    p.WaitForExit(3000);
                }

                if (proc.IsExplorer && autoRestartExplorer)
                {
                    Thread.Sleep(350);
                    EnsureExplorerRunning();
                    return OperationResult.Ok(string.Format("已重启资源管理器 ({0}.exe, PID {1})", proc.ProcessName, proc.Pid));
                }

                return OperationResult.Ok(string.Format("已结束进程 {0}.exe (PID {1})", proc.ProcessName, proc.Pid));
            }
            catch (ArgumentException)
            {
                return OperationResult.Ok(string.Format("进程 {0}.exe (PID {1}) 已退出。", proc.ProcessName, proc.Pid));
            }
            catch (Win32Exception ex)
            {
                // Fallback to raw TerminateProcess
                IntPtr hProc = NativeMethods.OpenProcess(NativeMethods.PROCESS_TERMINATE, false, proc.Pid);
                if (hProc != IntPtr.Zero)
                {
                    try
                    {
                        if (NativeMethods.TerminateProcess(hProc, 1))
                        {
                            if (proc.IsExplorer && autoRestartExplorer)
                            {
                                Thread.Sleep(350);
                                EnsureExplorerRunning();
                            }
                            return OperationResult.Ok(string.Format("已强制结束进程 {0}.exe (PID {1})", proc.ProcessName, proc.Pid));
                        }
                    }
                    finally
                    {
                        NativeMethods.CloseHandle(hProc);
                    }
                }

                if (ex.NativeErrorCode == 5)
                {
                    return OperationResult.Fail(
                        string.Format("无法结束 {0}.exe (PID {1})：权限不足", proc.ProcessName, proc.Pid),
                        "该进程可能以管理员或系统权限运行，请点击右上角「以管理员身份重启」后重试。");
                }

                return OperationResult.Fail(
                    string.Format("结束 {0}.exe (PID {1}) 失败：{2}", proc.ProcessName, proc.Pid, ex.Message));
            }
            catch (Exception ex)
            {
                return OperationResult.Fail(
                    string.Format("结束 {0}.exe (PID {1}) 失败：{2}", proc.ProcessName, proc.Pid, ex.Message));
            }
        }

        public OperationResult SafeEjectDrive(UsbDriveInfo drive)
        {
            if (drive == null)
            {
                return OperationResult.Fail("未选择要弹出的设备。");
            }

            if (!drive.IsUsbOrRemovable)
            {
                return OperationResult.Fail(
                    "无法弹出本地固定磁盘",
                    string.Format("「{0}」为本地固定磁盘（{1}），为保护系统安全已禁止弹出。", drive.FriendlyName, drive.BusTypeName));
            }

            List<string> letters = new List<string>();
            for (int i = 0; i < drive.Partitions.Count; i++)
            {
                letters.Add(drive.Partitions[i].DriveLetter);
            }

            // 1. Close Explorer windows browsing this device first
            int closedWin = CloseExplorerWindowsForDrives(letters);
            if (closedWin > 0)
            {
                Thread.Sleep(250);
            }

            // 2. Best-effort flush cached writes on each partition, then immediately close handles
            for (int i = 0; i < letters.Count; i++)
            {
                TryFlushVolume(letters[i]);
            }

            // 3. Primary Windows Safe Removal via CfgMgr32 CM_Request_Device_EjectW
            uint diskDevInst = UsbDriveService.FindPhysicalDiskDevInst(drive.DiskNumber);
            uint ejectDevInst = UsbDriveService.FindRemovableParentDevInst(diskDevInst);

            NativeMethods.PNP_VETO_TYPE lastVetoType = NativeMethods.PNP_VETO_TYPE.PNP_VetoTypeUnknown;
            string lastVetoName = string.Empty;
            uint lastCr = 0xFFFFFFFF;

            if (ejectDevInst != 0)
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    NativeMethods.PNP_VETO_TYPE vetoType;
                    StringBuilder vetoName = new StringBuilder(512);
                    uint cr = NativeMethods.CM_Request_Device_EjectW(
                        ejectDevInst,
                        out vetoType,
                        vetoName,
                        vetoName.Capacity,
                        0);

                    lastCr = cr;
                    lastVetoType = vetoType;
                    lastVetoName = vetoName.ToString();

                    if (cr == NativeMethods.CR_SUCCESS && vetoType == NativeMethods.PNP_VETO_TYPE.PNP_VetoTypeUnknown)
                    {
                        return OperationResult.Ok(
                            string.Format("已安全弹出「{0}」({1})", drive.FriendlyName, drive.ShortLetters),
                            "现在可以安全拔出该 USB 设备或移动硬盘。");
                    }

                    if (vetoType == NativeMethods.PNP_VETO_TYPE.PNP_VetoAlreadyRemoved)
                    {
                        return OperationResult.Ok(
                            string.Format("设备「{0}」已移除。", drive.FriendlyName));
                    }

                    if (attempt < 2)
                    {
                        Thread.Sleep(450);
                    }
                }
            }

            // 4. Fallback: Lock + Dismount + Eject IOCTL per volume (especially helpful for certain card readers / USB sticks)
            if (drive.IsRemovableMedia && letters.Count > 0)
            {
                bool allDismounted = true;
                for (int i = 0; i < letters.Count; i++)
                {
                    if (!TryLockDismountEjectVolume(letters[i]))
                    {
                        allDismounted = false;
                    }
                }

                if (allDismounted)
                {
                    // Retry PnP eject once more after dismount
                    if (ejectDevInst != 0)
                    {
                        NativeMethods.PNP_VETO_TYPE vetoType;
                        StringBuilder vetoName = new StringBuilder(512);
                        NativeMethods.CM_Request_Device_EjectW(ejectDevInst, out vetoType, vetoName, vetoName.Capacity, 0);
                    }
                    return OperationResult.Ok(
                        string.Format("已安全卸载并弹出「{0}」({1})", drive.FriendlyName, drive.ShortLetters),
                        "卷已成功卸载，现在可以安全拔出设备。");
                }
            }

            // 5. Build helpful failure diagnosis
            string reason = DescribeVetoReason(lastVetoType, lastVetoName, lastCr);
            return OperationResult.Fail(
                string.Format("安全弹出「{0}」被系统拒绝", drive.FriendlyName),
                reason);
        }

        public OneClickResult OneClickTerminateAndEject(
            UsbDriveInfo drive,
            List<OccupyingProcessInfo> selectedProcesses,
            LockDetectorService detector,
            Action<string> onProgress)
        {
            OneClickResult res = new OneClickResult();

            if (drive == null)
            {
                res.SummaryMessage = "未选择任何设备。";
                return res;
            }

            List<string> letters = new List<string>();
            for (int i = 0; i < drive.Partitions.Count; i++)
            {
                letters.Add(drive.Partitions[i].DriveLetter);
            }

            // Step 1: Close Explorer windows pointing to this drive cleanly first
            Report(onProgress, "正在关闭占用该磁盘的资源管理器窗口...");
            res.ExplorerWindowsClosed = CloseExplorerWindowsForDrives(letters);
            if (res.ExplorerWindowsClosed > 0)
            {
                Thread.Sleep(300);
            }

            // Step 2: Terminate all selected non-Explorer processes first
            OccupyingProcessInfo selectedExplorer = null;
            if (selectedProcesses != null)
            {
                for (int i = 0; i < selectedProcesses.Count; i++)
                {
                    OccupyingProcessInfo p = selectedProcesses[i];
                    if (!p.IsSelectedForKill) continue;

                    if (p.IsExplorer)
                    {
                        selectedExplorer = p;
                        continue;
                    }

                    Report(onProgress, string.Format("正在结束进程 {0}.exe (PID {1})...", p.ProcessName, p.Pid));
                    OperationResult killRes = TerminateProcess(p, false);
                    if (killRes.Success)
                    {
                        res.ProcessesTerminated++;
                    }
                    else
                    {
                        res.FailedTerminations.Add(killRes.Message);
                    }
                }
            }

            // Step 3: If explorer.exe was selected, check if closing windows was enough before restarting explorer.exe
            if (selectedExplorer != null)
            {
                Thread.Sleep(250);
                bool explorerStillLocking = false;
                if (detector != null)
                {
                    ScanResult check = detector.ScanPartitions(drive.Partitions);
                    for (int i = 0; i < check.Processes.Count; i++)
                    {
                        if (check.Processes[i].IsExplorer)
                        {
                            explorerStillLocking = true;
                            break;
                        }
                    }
                }

                if (explorerStillLocking)
                {
                    Report(onProgress, "资源管理器仍有残留句柄，正在重启 explorer.exe...");
                    OperationResult expRes = TerminateProcess(selectedExplorer, true);
                    if (expRes.Success)
                    {
                        res.ProcessesTerminated++;
                    }
                    else
                    {
                        res.FailedTerminations.Add(expRes.Message);
                    }
                }
            }

            // Step 4: Brief settle wait so OS releases all closed handles
            if (res.ProcessesTerminated > 0 || res.ExplorerWindowsClosed > 0)
            {
                Report(onProgress, "正在等待系统释放文件句柄...");
                Thread.Sleep(500);
            }

            // Step 5: Safe eject the physical USB device
            Report(onProgress, string.Format("正在安全弹出「{0}」...", drive.FriendlyName));
            OperationResult ejectRes = SafeEjectDrive(drive);
            res.EjectSucceeded = ejectRes.Success;

            if (ejectRes.Success)
            {
                StringBuilder sb = new StringBuilder();
                sb.Append(ejectRes.Message);
                if (res.ProcessesTerminated > 0 || res.ExplorerWindowsClosed > 0)
                {
                    sb.AppendFormat("（已结束 {0} 个进程", res.ProcessesTerminated);
                    if (res.ExplorerWindowsClosed > 0)
                    {
                        sb.AppendFormat("，关闭 {0} 个资源管理器窗口", res.ExplorerWindowsClosed);
                    }
                    sb.Append("）");
                }
                res.SummaryMessage = sb.ToString();
                res.DetailMessage = ejectRes.Detail;
            }
            else
            {
                res.SummaryMessage = ejectRes.Message;
                StringBuilder detail = new StringBuilder();
                if (!string.IsNullOrEmpty(ejectRes.Detail))
                {
                    detail.Append(ejectRes.Detail);
                }
                if (res.FailedTerminations.Count > 0)
                {
                    if (detail.Length > 0) detail.Append(" ");
                    detail.AppendFormat("另有 {0} 个进程结束失败（可能需要管理员权限）。", res.FailedTerminations.Count);
                }
                res.DetailMessage = detail.ToString();
            }

            return res;
        }

        private static void Report(Action<string> callback, string msg)
        {
            if (callback != null) callback(msg);
        }

        private static void EnsureExplorerRunning()
        {
            try
            {
                Process[] existing = Process.GetProcessesByName("explorer");
                bool running = existing != null && existing.Length > 0;
                if (existing != null)
                {
                    for (int i = 0; i < existing.Length; i++) existing[i].Dispose();
                }

                if (!running)
                {
                    Process.Start("explorer.exe");
                }
            }
            catch { }
        }

        private static void TryFlushVolume(string driveLetter)
        {
            IntPtr hVol = NativeMethods.CreateFileW(
                @"\\.\" + driveLetter,
                NativeMethods.GENERIC_READ | NativeMethods.GENERIC_WRITE,
                NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
                IntPtr.Zero,
                NativeMethods.OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (hVol != NativeMethods.INVALID_HANDLE_VALUE && hVol != IntPtr.Zero)
            {
                try
                {
                    NativeMethods.FlushFileBuffers(hVol);
                }
                finally
                {
                    NativeMethods.CloseHandle(hVol);
                }
            }
        }

        private static bool TryLockDismountEjectVolume(string driveLetter)
        {
            IntPtr hVol = NativeMethods.CreateFileW(
                @"\\.\" + driveLetter,
                NativeMethods.GENERIC_READ | NativeMethods.GENERIC_WRITE,
                NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
                IntPtr.Zero,
                NativeMethods.OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (hVol == NativeMethods.INVALID_HANDLE_VALUE || hVol == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                uint bytesReturned;
                bool locked = false;
                for (int i = 0; i < 4; i++)
                {
                    if (NativeMethods.DeviceIoControl(
                        hVol, NativeMethods.FSCTL_LOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out bytesReturned, IntPtr.Zero))
                    {
                        locked = true;
                        break;
                    }
                    Thread.Sleep(250);
                }

                if (!locked) return false;

                NativeMethods.DeviceIoControl(
                    hVol, NativeMethods.FSCTL_DISMOUNT_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out bytesReturned, IntPtr.Zero);

                // Allow media removal
                NativeMethods.PREVENT_MEDIA_REMOVAL pmr = new NativeMethods.PREVENT_MEDIA_REMOVAL();
                pmr.PreventMediaRemoval = false;
                int pmrSize = Marshal.SizeOf(typeof(NativeMethods.PREVENT_MEDIA_REMOVAL));
                IntPtr pmrPtr = Marshal.AllocHGlobal(pmrSize);
                try
                {
                    Marshal.StructureToPtr(pmr, pmrPtr, false);
                    NativeMethods.DeviceIoControl(
                        hVol, NativeMethods.IOCTL_STORAGE_MEDIA_REMOVAL, pmrPtr, (uint)pmrSize, IntPtr.Zero, 0, out bytesReturned, IntPtr.Zero);
                }
                finally
                {
                    Marshal.FreeHGlobal(pmrPtr);
                }

                NativeMethods.DeviceIoControl(
                    hVol, NativeMethods.IOCTL_STORAGE_EJECT_MEDIA, IntPtr.Zero, 0, IntPtr.Zero, 0, out bytesReturned, IntPtr.Zero);

                return true;
            }
            finally
            {
                NativeMethods.CloseHandle(hVol);
            }
        }

        private static string DescribeVetoReason(NativeMethods.PNP_VETO_TYPE vetoType, string vetoName, uint cr)
        {
            string suffix = string.IsNullOrWhiteSpace(vetoName) ? string.Empty : ("（来源：" + vetoName.Trim() + "）");
            switch (vetoType)
            {
                case NativeMethods.PNP_VETO_TYPE.PNP_VetoOutstandingOpen:
                    return "仍有未关闭的文件或内核句柄占用该设备" + suffix + "。建议点击「重新扫描」查看残留进程，或以管理员身份运行后重试。";
                case NativeMethods.PNP_VETO_TYPE.PNP_VetoWindowsApp:
                    return "有应用程序阻止了弹出" + suffix + "。请重新扫描并结束对应程序。";
                case NativeMethods.PNP_VETO_TYPE.PNP_VetoWindowsService:
                    return "有 Windows 系统服务正在使用该设备" + suffix + "（例如索引服务或杀毒软件实时扫描），请稍候再试或以管理员权限扫描。";
                case NativeMethods.PNP_VETO_TYPE.PNP_VetoDriver:
                case NativeMethods.PNP_VETO_TYPE.PNP_VetoLegacyDriver:
                    return "驱动程序阻止了设备弹出" + suffix + "，请确认没有正在进行的磁盘读写或虚拟镜像挂载。";
                case NativeMethods.PNP_VETO_TYPE.PNP_VetoPendingClose:
                    return "系统正在关闭该设备的打开句柄" + suffix + "，请等待 1~2 秒后重试弹出。";
                case NativeMethods.PNP_VETO_TYPE.PNP_VetoInsufficientRights:
                    return "当前权限不足，请点击右上角「以管理员身份重启」后重试。";
                default:
                    if (cr != 0xFFFFFFFF && cr != NativeMethods.CR_SUCCESS)
                    {
                        return string.Format("设备当前仍被系统或隐藏进程占用（错误码 0x{0:X}）{1}。建议以管理员身份运行重新扫描。", cr, suffix);
                    }
                    return "设备当前仍被占用" + suffix + "，请重新扫描确认是否有残留程序。";
            }
        }
    }
}
