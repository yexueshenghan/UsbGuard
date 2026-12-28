using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using UsbGuard.Models;
using UsbGuard.Native;
using UsbGuard.Services;

namespace UsbGuard
{
    public partial class MainWindow : Window
    {
        private readonly UsbDriveService _driveService = new UsbDriveService();
        private readonly LockDetectorService _lockDetector = new LockDetectorService();
        private readonly ProcessAndEjectService _processService = new ProcessAndEjectService();

        private readonly ObservableCollection<UsbDriveInfo> _drives = new ObservableCollection<UsbDriveInfo>();
        private readonly ObservableCollection<OccupyingProcessInfo> _visibleProcesses = new ObservableCollection<OccupyingProcessInfo>();
        private List<OccupyingProcessInfo> _allScannedProcesses = new List<OccupyingProcessInfo>();

        private UsbDriveInfo _selectedDrive;
        private bool _isBusy;
        private bool _isAllExpanded;
        private bool _suppressScopeChange;
        private DispatcherTimer _deviceChangeTimer;

        private class PartitionScopeItem
        {
            public string Label { get; set; }
            public List<UsbPartitionInfo> Partitions { get; set; }

            public override string ToString()
            {
                return Label;
            }
        }

        public MainWindow()
        {
            InitializeComponent();
            ListDrives.ItemsSource = _drives;
            ItemsProcesses.ItemsSource = _visibleProcesses;

            Loaded += MainWindow_Loaded;
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            UpdatePrivilegeBadge();
            SetupDeviceChangeHook();
            RefreshDrivesList(true);
        }

        private void SetupDeviceChangeHook()
        {
            _deviceChangeTimer = new DispatcherTimer();
            _deviceChangeTimer.Interval = TimeSpan.FromMilliseconds(500);
            _deviceChangeTimer.Tick += delegate(object s, EventArgs args)
            {
                _deviceChangeTimer.Stop();
                if (!_isBusy)
                {
                    RefreshDrivesList(true);
                }
            };

            HwndSource source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            if (source != null)
            {
                source.AddHook(WndProc);
            }
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == NativeMethods.WM_DEVICECHANGE)
            {
                int evt = wParam.ToInt32();
                if (evt == NativeMethods.DBT_DEVICEARRIVAL ||
                    evt == NativeMethods.DBT_DEVICEREMOVECOMPLETE ||
                    evt == NativeMethods.DBT_DEVNODES_CHANGED)
                {
                    if (_deviceChangeTimer != null)
                    {
                        _deviceChangeTimer.Stop();
                        _deviceChangeTimer.Start();
                    }
                }
            }
            return IntPtr.Zero;
        }

        private void UpdatePrivilegeBadge()
        {
            bool elevated = LockDetectorService.IsProcessElevated();
            if (elevated)
            {
                BadgePrivilege.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#ECFDF5"));
                BadgePrivilege.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#A7F3D0"));
                DotPrivilege.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#059669"));
                TxtPrivilege.Text = "管理员模式 · 完整检测权限";
                TxtPrivilege.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#065F46"));
                BtnElevate.ToolTip = "当前已以管理员身份运行，可检测并结束绝大多数系统与高权限进程";
            }
            else
            {
                BadgePrivilege.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FFFBEB"));
                BadgePrivilege.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FDE68A"));
                DotPrivilege.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D97706"));
                TxtPrivilege.Text = "标准权限 · 点击以管理员重启";
                TxtPrivilege.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#B45309"));
                BtnElevate.ToolTip = "以管理员身份重新启动以检测高权限/系统服务占用";
            }
        }

        private void BtnElevate_Click(object sender, RoutedEventArgs e)
        {
            if (LockDetectorService.IsProcessElevated())
            {
                ShowBanner("info", "当前已处于管理员模式", "程序已拥有完整句柄检测与进程结束权限。");
                return;
            }

            try
            {
                string exePath = Process.GetCurrentProcess().MainModule.FileName;
                ProcessStartInfo psi = new ProcessStartInfo(exePath);
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                Process.Start(psi);
                Application.Current.Shutdown();
            }
            catch (Exception ex)
            {
                ShowBanner("warning", "已取消或无法提升权限", ex.Message);
            }
        }

        private void RefreshDrivesList(bool preserveSelection)
        {
            bool includeFixed = ChkShowFixedDrives.IsChecked == true;
            int prevDiskNumber = _selectedDrive != null ? _selectedDrive.DiskNumber : -999;
            string prevLetters = _selectedDrive != null ? _selectedDrive.ShortLetters : string.Empty;

            List<UsbDriveInfo> found = _driveService.GetDrives(includeFixed);

            _drives.Clear();
            for (int i = 0; i < found.Count; i++)
            {
                _drives.Add(found[i]);
            }

            TxtDriveCount.Text = _drives.Count.ToString();
            PanelNoDrives.Visibility = _drives.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            if (_drives.Count == 0)
            {
                _selectedDrive = null;
                UpdateSelectedDriveHeader();
                _allScannedProcesses.Clear();
                ApplyProcessFilter();
                UpdateEmptyAndButtonsState();
                TxtStatusLeft.Text = "未检测到已连接的 U盘 或 移动硬盘";
                return;
            }

            UsbDriveInfo toSelect = _drives[0];
            if (preserveSelection && prevDiskNumber != -999)
            {
                for (int i = 0; i < _drives.Count; i++)
                {
                    if (_drives[i].DiskNumber == prevDiskNumber &&
                        string.Equals(_drives[i].ShortLetters, prevLetters, StringComparison.OrdinalIgnoreCase))
                    {
                        toSelect = _drives[i];
                        break;
                    }
                }
            }

            ListDrives.SelectedItem = toSelect;
        }

        private void ListDrives_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UsbDriveInfo selected = ListDrives.SelectedItem as UsbDriveInfo;
            _selectedDrive = selected;
            UpdateSelectedDriveHeader();

            if (_selectedDrive != null)
            {
                RunScanAsync();
            }
        }

        private void UpdateSelectedDriveHeader()
        {
            _suppressScopeChange = true;
            CmbPartitionScope.Items.Clear();

            if (_selectedDrive == null)
            {
                TxtSelectedDriveName.Text = "请在左侧选择 USB 设备";
                BadgeSelectedBus.Visibility = Visibility.Collapsed;
                TxtSelectedCapacity.Text = string.Empty;
                CmbPartitionScope.IsEnabled = false;
                _suppressScopeChange = false;
                UpdateEmptyAndButtonsState();
                return;
            }

            TxtSelectedDriveName.Text = _selectedDrive.FriendlyName;
            TxtSelectedBus.Text = _selectedDrive.DeviceCategoryTag;
            BadgeSelectedBus.Visibility = Visibility.Visible;
            TxtSelectedCapacity.Text = _selectedDrive.CapacityText;
            CmbPartitionScope.IsEnabled = true;

            if (_selectedDrive.Partitions.Count > 1)
            {
                CmbPartitionScope.Items.Add(new PartitionScopeItem
                {
                    Label = string.Format("全部分区 ({0})", _selectedDrive.ShortLetters),
                    Partitions = new List<UsbPartitionInfo>(_selectedDrive.Partitions)
                });
            }

            for (int i = 0; i < _selectedDrive.Partitions.Count; i++)
            {
                UsbPartitionInfo p = _selectedDrive.Partitions[i];
                CmbPartitionScope.Items.Add(new PartitionScopeItem
                {
                    Label = p.DisplayBadge + (string.IsNullOrEmpty(p.FileSystem) ? "" : (" · " + p.FileSystem)),
                    Partitions = new List<UsbPartitionInfo> { p }
                });
            }

            if (CmbPartitionScope.Items.Count > 0)
            {
                CmbPartitionScope.SelectedIndex = 0;
            }

            _suppressScopeChange = false;
            UpdateEmptyAndButtonsState();
        }

        private List<UsbPartitionInfo> GetCurrentTargetPartitions()
        {
            PartitionScopeItem scope = CmbPartitionScope.SelectedItem as PartitionScopeItem;
            if (scope != null && scope.Partitions != null)
            {
                return scope.Partitions;
            }
            if (_selectedDrive != null)
            {
                return _selectedDrive.Partitions;
            }
            return new List<UsbPartitionInfo>();
        }

        private void CmbPartitionScope_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressScopeChange || _selectedDrive == null) return;
            RunScanAsync();
        }

        private void BtnRefreshDrives_Click(object sender, RoutedEventArgs e)
        {
            HideBanner();
            RefreshDrivesList(true);
        }

        private void ChkShowFixedDrives_Changed(object sender, RoutedEventArgs e)
        {
            RefreshDrivesList(true);
        }

        private void BtnRescan_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedDrive == null) return;
            HideBanner();
            RunScanAsync();
        }

        private async void RunScanAsync()
        {
            if (_selectedDrive == null || _isBusy) return;

            List<UsbPartitionInfo> targets = GetCurrentTargetPartitions();
            if (targets.Count == 0) return;

            SetBusy(true, "正在扫描系统内核句柄、已加载模块与资源管理器窗口...");

            ScanResult scanResult = await Task.Run(delegate()
            {
                return _lockDetector.ScanPartitions(targets);
            });

            _allScannedProcesses = scanResult.Processes ?? new List<OccupyingProcessInfo>();
            _isAllExpanded = false;
            BtnToggleExpandAll.Content = "展开全部详情";

            ApplyProcessFilter();
            SetBusy(false, null);

            TxtStatusLeft.Text = string.Format(
                "上次扫描耗时 {0} ms  ·  已检查 {1:N0} 个文件句柄  ·  发现 {2} 个占用进程",
                scanResult.ElapsedMilliseconds,
                scanResult.TotalHandlesInspected,
                _allScannedProcesses.Count);

            if (!scanResult.IsElevated && scanResult.AccessDeniedProcesses > 0)
            {
                TxtStatusRight.Text = string.Format("提示：有 {0} 个高权限/系统进程无法读取句柄，如需全面检测请以管理员重启", scanResult.AccessDeniedProcesses);
            }
            else if (scanResult.TimedOutHandles > 0)
            {
                TxtStatusRight.Text = string.Format("已安全跳过 {0} 个阻塞句柄", scanResult.TimedOutHandles);
            }
            else
            {
                TxtStatusRight.Text = "USB 热插拔实时监控已开启";
            }
        }

        private void ApplyProcessFilter()
        {
            string query = TxtFilter.Text != null ? TxtFilter.Text.Trim() : string.Empty;
            TxtFilterPlaceholder.Visibility = string.IsNullOrEmpty(query) ? Visibility.Visible : Visibility.Collapsed;

            _visibleProcesses.Clear();
            for (int i = 0; i < _allScannedProcesses.Count; i++)
            {
                OccupyingProcessInfo p = _allScannedProcesses[i];
                if (MatchesQuery(p, query))
                {
                    _visibleProcesses.Add(p);
                }
            }

            UpdateEmptyAndButtonsState();
        }

        private static bool MatchesQuery(OccupyingProcessInfo p, string query)
        {
            if (string.IsNullOrEmpty(query)) return true;
            if (p.DisplayName != null && p.DisplayName.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (p.ProcessName != null && p.ProcessName.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (p.Pid.ToString().IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (p.WindowTitle != null && p.WindowTitle.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            for (int i = 0; i < p.Locks.Count; i++)
            {
                if (p.Locks[i].Path != null && p.Locks[i].Path.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }
            return false;
        }

        private void UpdateEmptyAndButtonsState()
        {
            bool hasDrive = _selectedDrive != null;
            bool canEject = hasDrive && _selectedDrive.IsUsbOrRemovable;

            BtnRescan.IsEnabled = hasDrive && !_isBusy;
            BtnSafeEject.IsEnabled = canEject && !_isBusy;
            BtnOneClickKillEject.IsEnabled = canEject && !_isBusy;
            BtnEmptyQuickEject.Visibility = canEject ? Visibility.Visible : Visibility.Collapsed;

            int totalCount = _allScannedProcesses.Count;
            int selectedKillCount = 0;
            for (int i = 0; i < _allScannedProcesses.Count; i++)
            {
                if (_allScannedProcesses[i].IsSelectedForKill) selectedKillCount++;
            }

            if (!hasDrive)
            {
                TxtProcessSummary.Text = "请先选择设备";
                BtnOneClickKillEject.Content = "一键终结并弹出";
                PanelNoLocks.Visibility = Visibility.Collapsed;
                ScrollProcesses.Visibility = Visibility.Collapsed;
                ChkSelectAll.IsChecked = false;
                ChkSelectAll.IsEnabled = false;
                return;
            }

            ChkSelectAll.IsEnabled = totalCount > 0 && !_isBusy;
            if (totalCount == 0)
            {
                TxtProcessSummary.Text = "检测通过 · 未发现占用进程";
                ChkSelectAll.IsChecked = false;
                BtnOneClickKillEject.Content = "一键安全弹出";
                if (!_isBusy)
                {
                    PanelNoLocks.Visibility = Visibility.Visible;
                    ScrollProcesses.Visibility = Visibility.Collapsed;
                    TxtNoLocksTitle.Text = canEject
                        ? "当前没有任何程序占用该设备"
                        : "当前没有任何程序占用该本地磁盘";
                    TxtNoLocksSub.Text = canEject
                        ? "未检测到打开的文件句柄、目录占用、资源管理器窗口或运行中的程序，可以直接安全弹出。"
                        : "本地固定磁盘仅支持占用检测与进程结束，不支持弹出操作。";
                }
            }
            else
            {
                TxtProcessSummary.Text = string.Format("检测到 {0} 个占用进程（已勾选 {1} 个）", totalCount, selectedKillCount);
                ChkSelectAll.IsChecked = selectedKillCount == totalCount ? (bool?)true : (selectedKillCount == 0 ? (bool?)false : null);
                BtnOneClickKillEject.Content = selectedKillCount > 0
                    ? string.Format("一键终结 ({0}) 并弹出", selectedKillCount)
                    : "一键终结并弹出";

                if (!_isBusy)
                {
                    PanelNoLocks.Visibility = Visibility.Collapsed;
                    ScrollProcesses.Visibility = Visibility.Visible;
                }
            }
        }

        private void SetBusy(bool busy, string statusText)
        {
            _isBusy = busy;
            if (busy)
            {
                TxtScanningStatus.Text = string.IsNullOrEmpty(statusText) ? "正在处理..." : statusText;
                PanelScanning.Visibility = Visibility.Visible;
                PanelNoLocks.Visibility = Visibility.Collapsed;
                ScrollProcesses.Visibility = Visibility.Collapsed;
                ListDrives.IsEnabled = false;
            }
            else
            {
                PanelScanning.Visibility = Visibility.Collapsed;
                ListDrives.IsEnabled = true;
            }
            UpdateEmptyAndButtonsState();
        }

        // ==================== PROCESS ACTIONS ====================

        private async void BtnKillSingleProcess_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            OccupyingProcessInfo proc = btn != null ? btn.Tag as OccupyingProcessInfo : null;
            if (proc == null || _isBusy) return;

            if (proc.IsSystemCritical)
            {
                MessageBoxResult warn = MessageBox.Show(
                    string.Format("「{0}」({1}.exe, PID {2}) 属于 Windows 系统关键进程。\n\n强制结束它可能导致桌面异常或系统不稳定，确定仍要结束吗？",
                        proc.DisplayName, proc.ProcessName, proc.Pid),
                    "高风险进程警告",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (warn != MessageBoxResult.Yes) return;
            }
            else if (proc.IsExplorer)
            {
                MessageBoxResult warn = MessageBox.Show(
                    "结束 explorer.exe 将短暂重启 Windows 任务栏和桌面（重启后会自动恢复）。\n\n提示：您也可以先点击「关闭占用窗口」无感释放占用。\n是否继续结束并重启 explorer.exe？",
                    "重启资源管理器确认",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (warn != MessageBoxResult.Yes) return;
            }

            SetBusy(true, string.Format("正在结束进程 {0}.exe (PID {1})...", proc.ProcessName, proc.Pid));

            OperationResult res = await Task.Run(delegate()
            {
                return _processService.TerminateProcess(proc, true);
            });

            SetBusy(false, null);

            if (res.Success)
            {
                ShowBanner("success", res.Message, res.Detail ?? "正在重新扫描以确认占用是否已清除...");
                RunScanAsync();
            }
            else
            {
                ShowBanner("error", res.Message, res.Detail);
            }
        }

        private async void BtnCloseExplorerWindows_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedDrive == null || _isBusy) return;

            List<string> letters = new List<string>();
            List<UsbPartitionInfo> targets = GetCurrentTargetPartitions();
            for (int i = 0; i < targets.Count; i++)
            {
                letters.Add(targets[i].DriveLetter);
            }

            SetBusy(true, "正在关闭浏览该设备的资源管理器窗口...");

            int closed = await Task.Run(delegate()
            {
                int c = _processService.CloseExplorerWindowsForDrives(letters);
                if (c > 0) System.Threading.Thread.Sleep(350);
                return c;
            });

            SetBusy(false, null);

            if (closed > 0)
            {
                ShowBanner("success", string.Format("已关闭 {0} 个占用该设备的资源管理器窗口", closed), "桌面与任务栏不受影响，正在重新扫描...");
            }
            else
            {
                ShowBanner("warning", "未找到指向该设备的文件夹窗口", "资源管理器可能正通过预览或后台句柄占用该设备，可尝试点击右侧「结束进程」自动重启资源管理器。");
            }

            RunScanAsync();
        }

        private async void BtnSafeEject_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedDrive == null || !_selectedDrive.IsUsbOrRemovable || _isBusy) return;

            UsbDriveInfo targetDrive = _selectedDrive;
            SetBusy(true, string.Format("正在安全弹出「{0}」({1})...", targetDrive.FriendlyName, targetDrive.ShortLetters));

            OperationResult res = await Task.Run(delegate()
            {
                return _processService.SafeEjectDrive(targetDrive);
            });

            SetBusy(false, null);

            if (res.Success)
            {
                ShowBanner("success", res.Message, res.Detail);
                RefreshDrivesList(false);
            }
            else
            {
                ShowBanner("error", res.Message, res.Detail);
                RunScanAsync();
            }
        }

        private async void BtnOneClickKillEject_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedDrive == null || !_selectedDrive.IsUsbOrRemovable || _isBusy) return;

            UsbDriveInfo targetDrive = _selectedDrive;

            // Always scan ALL partitions of this physical USB drive before one-click eject
            List<OccupyingProcessInfo> toKill = new List<OccupyingProcessInfo>();
            bool hasCritical = false;

            if (targetDrive.Partitions.Count > 1 && GetCurrentTargetPartitions().Count < targetDrive.Partitions.Count)
            {
                // User was filtering a single partition on a multi-partition USB drive; scan whole physical device first
                SetBusy(true, string.Format("正在检查「{0}」全部分区 ({1}) 的占用情况...", targetDrive.FriendlyName, targetDrive.ShortLetters));
                ScanResult fullScan = await Task.Run(delegate()
                {
                    return _lockDetector.ScanPartitions(targetDrive.Partitions);
                });
                SetBusy(false, null);
                _allScannedProcesses = fullScan.Processes ?? new List<OccupyingProcessInfo>();
                ApplyProcessFilter();
            }

            for (int i = 0; i < _allScannedProcesses.Count; i++)
            {
                if (_allScannedProcesses[i].IsSelectedForKill)
                {
                    toKill.Add(_allScannedProcesses[i]);
                    if (_allScannedProcesses[i].IsSystemCritical) hasCritical = true;
                }
            }

            if (toKill.Count > 0)
            {
                System.Text.StringBuilder prompt = new System.Text.StringBuilder();
                prompt.AppendFormat("即将终结以下 {0} 个占用进程，并安全弹出「{1}」({2})：\n\n",
                    toKill.Count, targetDrive.FriendlyName, targetDrive.ShortLetters);

                int showMax = Math.Min(toKill.Count, 8);
                for (int i = 0; i < showMax; i++)
                {
                    OccupyingProcessInfo p = toKill[i];
                    string extra = p.IsExplorer ? "（优先仅关闭窗口）" : (p.IsSystemCritical ? "【系统关键】" : "");
                    prompt.AppendFormat("  • {0} ({1}.exe, PID {2}) {3}\n", p.DisplayName, p.ProcessName, p.Pid, extra);
                }
                if (toKill.Count > showMax)
                {
                    prompt.AppendFormat("  ... 以及其余 {0} 个进程\n", toKill.Count - showMax);
                }

                if (hasCritical)
                {
                    prompt.Append("\n⚠ 警告：勾选列表中包含系统关键进程，强制结束可能引发系统异常！");
                }
                else
                {
                    prompt.Append("\n提示：被强制结束的程序中未保存的数据可能会丢失。是否继续？");
                }

                MessageBoxResult confirm = MessageBox.Show(
                    prompt.ToString(),
                    "一键终结并安全弹出确认",
                    MessageBoxButton.YesNo,
                    hasCritical ? MessageBoxImage.Warning : MessageBoxImage.Question);

                if (confirm != MessageBoxResult.Yes) return;
            }

            SetBusy(true, "正在执行一键终结并安全弹出...");

            OneClickResult res = await Task.Run(delegate()
            {
                return _processService.OneClickTerminateAndEject(
                    targetDrive,
                    toKill,
                    _lockDetector,
                    delegate(string msg)
                    {
                        Dispatcher.BeginInvoke(new Action(delegate()
                        {
                            TxtScanningStatus.Text = msg;
                        }));
                    });
            });

            SetBusy(false, null);

            if (res.EjectSucceeded)
            {
                ShowBanner("success", res.SummaryMessage, res.DetailMessage);
                RefreshDrivesList(false);
            }
            else
            {
                ShowBanner("error", res.SummaryMessage, res.DetailMessage);
                RunScanAsync();
            }
        }

        // ==================== UI HELPERS ====================

        private void ChkSelectAll_Click(object sender, RoutedEventArgs e)
        {
            bool selectAll = ChkSelectAll.IsChecked == true;
            for (int i = 0; i < _allScannedProcesses.Count; i++)
            {
                OccupyingProcessInfo p = _allScannedProcesses[i];
                // Keep critical processes unchecked on bulk "Select All" unless manually checked individually
                p.IsSelectedForKill = selectAll && !p.IsSystemCritical;
            }
            UpdateEmptyAndButtonsState();
        }

        private void ProcessCheckBox_Click(object sender, RoutedEventArgs e)
        {
            UpdateEmptyAndButtonsState();
        }

        private void TxtFilter_TextChanged(object sender, TextChangedEventArgs e)
        {
            ApplyProcessFilter();
        }

        private void BtnToggleExpandProcess_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            OccupyingProcessInfo proc = btn != null ? btn.Tag as OccupyingProcessInfo : null;
            if (proc != null)
            {
                proc.IsExpanded = !proc.IsExpanded;
            }
        }

        private void BtnToggleExpandAll_Click(object sender, RoutedEventArgs e)
        {
            _isAllExpanded = !_isAllExpanded;
            for (int i = 0; i < _allScannedProcesses.Count; i++)
            {
                _allScannedProcesses[i].IsExpanded = _isAllExpanded;
            }
            BtnToggleExpandAll.Content = _isAllExpanded ? "折叠全部详情" : "展开全部详情";
        }

        private void BtnCopyPath_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            string path = btn != null ? btn.Tag as string : null;
            if (!string.IsNullOrEmpty(path))
            {
                try
                {
                    Clipboard.SetText(path);
                    TxtStatusRight.Text = "已复制路径：" + path;
                }
                catch { }
            }
        }

        private void ShowBanner(string kind, string title, string detail)
        {
            TxtBannerTitle.Text = title ?? string.Empty;
            TxtBannerDetail.Text = detail ?? string.Empty;
            TxtBannerDetail.Visibility = string.IsNullOrWhiteSpace(detail) ? Visibility.Collapsed : Visibility.Visible;

            if (kind == "success")
            {
                BannerFeedback.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#ECFDF5"));
                BannerFeedback.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#A7F3D0"));
                TxtBannerTitle.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#065F46"));
                TxtBannerDetail.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#047857"));
            }
            else if (kind == "error")
            {
                BannerFeedback.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FFF1F2"));
                BannerFeedback.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FECDD3"));
                TxtBannerTitle.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#9F1239"));
                TxtBannerDetail.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#BE123C"));
            }
            else if (kind == "warning")
            {
                BannerFeedback.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FFFBEB"));
                BannerFeedback.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FDE68A"));
                TxtBannerTitle.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#92400E"));
                TxtBannerDetail.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#B45309"));
            }
            else
            {
                BannerFeedback.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#EFF6FF"));
                BannerFeedback.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#BFDBFE"));
                TxtBannerTitle.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1E40AF"));
                TxtBannerDetail.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1D4ED8"));
            }

            BannerFeedback.Visibility = Visibility.Visible;
        }

        private void HideBanner()
        {
            BannerFeedback.Visibility = Visibility.Collapsed;
        }

        private void BtnCloseBanner_Click(object sender, RoutedEventArgs e)
        {
            HideBanner();
        }
    }
}
