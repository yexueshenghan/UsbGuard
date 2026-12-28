using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using UsbGuard.Models;

namespace UsbGuard.Services
{
    /// <summary>
    /// Non-destructive CLI self-test harness (invoked via UsbGuard.exe --self-test).
    /// Tests USB discovery, kernel handle detection on a temporary test file held by a child process,
    /// and individual termination of that test child process WITHOUT ever touching user processes or ejecting real drives.
    /// </summary>
    public static class SelfTestRunner
    {
        public static int Run()
        {
            StringBuilder log = new StringBuilder();
            bool allPassed = true;

            try
            {
                log.AppendLine("=== UsbGuard Self-Test ===");
                log.AppendLine("Elevated: " + LockDetectorService.IsProcessElevated());

                UsbDriveService driveSvc = new UsbDriveService();
                List<UsbDriveInfo> usbDrives = driveSvc.GetDrives(false);
                List<UsbDriveInfo> allDrives = driveSvc.GetDrives(true);

                log.AppendLine(string.Format("Detected USB/Removable Devices: {0}", usbDrives.Count));
                for (int i = 0; i < usbDrives.Count; i++)
                {
                    UsbDriveInfo d = usbDrives[i];
                    uint diskDevInst = UsbDriveService.FindPhysicalDiskDevInst(d.DiskNumber);
                    uint remParent = UsbDriveService.FindRemovableParentDevInst(diskDevInst);
                    log.AppendLine(string.Format("  [USB] Disk {0}: {1} | Bus={2} | Partitions={3} | DevInst={4} -> RemovableParent={5}",
                        d.DiskNumber, d.FriendlyName, d.BusTypeName, d.DriveLettersText, diskDevInst, remParent));
                }

                log.AppendLine(string.Format("Total Drives (including fixed): {0}", allDrives.Count));
                for (int i = 0; i < allDrives.Count; i++)
                {
                    UsbDriveInfo d = allDrives[i];
                    log.AppendLine(string.Format("  [ALL] Disk {0}: {1} | USB={2} | Bus={3} | Partitions={4}",
                        d.DiskNumber, d.FriendlyName, d.IsUsbOrRemovable, d.BusTypeName, d.ShortLetters));
                }

                // Read-only scan on USB drives if present
                LockDetectorService detector = new LockDetectorService();
                if (usbDrives.Count > 0)
                {
                    ScanResult usbScan = detector.ScanPartitions(usbDrives[0].Partitions);
                    log.AppendLine(string.Format("Read-only scan on {0}: {1} processes found, {2} file handles inspected, {3} ms (AccessDenied={4}, TimedOut={5})",
                        usbDrives[0].ShortLetters, usbScan.Processes.Count, usbScan.TotalHandlesInspected,
                        usbScan.ElapsedMilliseconds, usbScan.AccessDeniedProcesses, usbScan.TimedOutHandles));
                    for (int i = 0; i < usbScan.Processes.Count; i++)
                    {
                        OccupyingProcessInfo p = usbScan.Processes[i];
                        log.AppendLine(string.Format("  -> PID {0} {1} ({2} locks) first={3}",
                            p.Pid, p.ProcessName, p.Locks.Count, p.Locks.Count > 0 ? p.Locks[0].Path : ""));
                    }
                }

                // Functional E2E test: spawn a harmless child powershell holding BOTH a ReadWrite file lock AND a CWD directory lock,
                // verify LockDetectorService detects that exact PID & file path, then terminate ONLY that child process and verify lock is gone!
                string tempDir = Path.Combine(Path.GetTempPath(), "usbguard_testdir_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDir);
                string tempFile = Path.Combine(tempDir, "lock_sample.tmp");
                File.WriteAllText(tempFile, "usbguard lock test");

                string tempDriveLetter = Path.GetPathRoot(tempFile).Substring(0, 2).ToUpperInvariant();
                UsbPartitionInfo testPart = new UsbPartitionInfo
                {
                    DriveLetter = tempDriveLetter,
                    RootPath = tempDriveLetter + "\\",
                    NtDevicePath = UsbDriveService.QueryNtDevicePath(tempDriveLetter)
                };

                Process holder = null;
                try
                {
                    string psScript = string.Format(
                        "$fs = [System.IO.File]::Open('{0}', 'Open', 'ReadWrite', 'Read'); Start-Sleep -Seconds 30; $fs.Close()",
                        tempFile.Replace("'", "''"));

                    ProcessStartInfo psi = new ProcessStartInfo
                    {
                        FileName = "powershell.exe",
                        Arguments = "-NoProfile -NonInteractive -Command \"" + psScript + "\"",
                        WorkingDirectory = tempDir,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };

                    holder = Process.Start(psi);
                    Thread.Sleep(1500); // wait for PowerShell to open the file handle

                    ScanResult scan = detector.ScanPartitions(new List<UsbPartitionInfo> { testPart });
                    OccupyingProcessInfo foundHolder = null;
                    for (int i = 0; i < scan.Processes.Count; i++)
                    {
                        if (scan.Processes[i].Pid == holder.Id)
                        {
                            foundHolder = scan.Processes[i];
                            break;
                        }
                    }

                    if (foundHolder != null)
                    {
                        bool exactFileMatched = false;
                        bool exactDirMatched = false;
                        for (int i = 0; i < foundHolder.Locks.Count; i++)
                        {
                            if (string.Equals(foundHolder.Locks[i].Path, tempFile, StringComparison.OrdinalIgnoreCase))
                            {
                                exactFileMatched = true;
                            }
                            if (string.Equals(foundHolder.Locks[i].Path, tempDir, StringComparison.OrdinalIgnoreCase))
                            {
                                exactDirMatched = true;
                            }
                        }

                        log.AppendLine(string.Format("[PASS] Detected lock holder PID={0} ({1}), exactFileMatched={2}, exactCwdDirMatched={3}, locks={4}, scanTime={5}ms",
                            foundHolder.Pid, foundHolder.ProcessName, exactFileMatched, exactDirMatched, foundHolder.Locks.Count, scan.ElapsedMilliseconds));

                        if (!exactFileMatched || !exactDirMatched)
                        {
                            allPassed = false;
                            log.AppendLine("[FAIL] Expected file=" + tempFile + " and dir=" + tempDir);
                        }

                        // Now test ProcessAndEjectService.TerminateProcess on our dummy holder
                        ProcessAndEjectService peSvc = new ProcessAndEjectService();
                        OperationResult killRes = peSvc.TerminateProcess(foundHolder, false);
                        log.AppendLine("[INFO] Kill result: Success=" + killRes.Success + " | " + killRes.Message);
                        if (!killRes.Success) allPassed = false;

                        Thread.Sleep(300);

                        // Rescan to verify holder PID is gone
                        ScanResult afterScan = detector.ScanPartitions(new List<UsbPartitionInfo> { testPart });
                        bool stillFound = false;
                        for (int i = 0; i < afterScan.Processes.Count; i++)
                        {
                            if (afterScan.Processes[i].Pid == holder.Id)
                            {
                                stillFound = true;
                                break;
                            }
                        }

                        if (!stillFound)
                        {
                            log.AppendLine("[PASS] Verified lock holder PID is completely cleared after termination.");
                        }
                        else
                        {
                            allPassed = false;
                            log.AppendLine("[FAIL] Lock holder PID still appeared after termination!");
                        }
                    }
                    else
                    {
                        allPassed = false;
                        log.AppendLine(string.Format("[FAIL] Could not detect lock holder PID={0} on {1}! (scanned {2} handles in {3}ms)",
                            holder.Id, tempDriveLetter, scan.TotalHandlesInspected, scan.ElapsedMilliseconds));
                    }
                }
                finally
                {
                    if (holder != null)
                    {
                        try
                        {
                            if (!holder.HasExited) holder.Kill();
                        }
                        catch { }
                        holder.Dispose();
                    }
                    try
                    {
                        if (File.Exists(tempFile)) File.Delete(tempFile);
                        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                allPassed = false;
                log.AppendLine("[EXCEPTION] " + ex.ToString());
            }

            log.AppendLine("Result: " + (allPassed ? "ALL_PASSED" : "FAILED"));

            string outFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "selftest_report.txt");
            File.WriteAllText(outFile, log.ToString(), Encoding.UTF8);
            return allPassed ? 0 : 1;
        }
    }
}
