using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Media;

namespace UsbGuard.Models
{
    public enum LockCategory
    {
        OpenFile,
        OpenDirectory,
        ExplorerWindow,
        RunningExecutable,
        LoadedModule
    }

    public class LockItem
    {
        public LockCategory Category { get; set; }
        public string DriveLetter { get; set; }
        public string Path { get; set; }

        public string CategoryLabel
        {
            get
            {
                switch (Category)
                {
                    case LockCategory.OpenFile: return "打开文件";
                    case LockCategory.OpenDirectory: return "占用目录";
                    case LockCategory.ExplorerWindow: return "资源管理器窗口";
                    case LockCategory.RunningExecutable: return "运行中的程序";
                    case LockCategory.LoadedModule: return "已加载模块";
                    default: return "句柄占用";
                }
            }
        }

        public string CategoryBadgeColor
        {
            get
            {
                switch (Category)
                {
                    case LockCategory.OpenFile: return "#2563EB";
                    case LockCategory.OpenDirectory: return "#7C3AED";
                    case LockCategory.ExplorerWindow: return "#D97706";
                    case LockCategory.RunningExecutable: return "#DC2626";
                    case LockCategory.LoadedModule: return "#059669";
                    default: return "#475569";
                }
            }
        }
    }

    public class UsbPartitionInfo
    {
        public string DriveLetter { get; set; } // e.g. "E:"
        public string RootPath { get; set; }    // e.g. "E:\\"
        public string VolumeLabel { get; set; }
        public string FileSystem { get; set; }
        public long TotalBytes { get; set; }
        public long FreeBytes { get; set; }
        public string NtDevicePath { get; set; } // e.g. "\Device\HarddiskVolume4"
        public int DiskNumber { get; set; }

        public long UsedBytes
        {
            get { return TotalBytes > FreeBytes ? TotalBytes - FreeBytes : 0; }
        }

        public double UsedPercent
        {
            get { return TotalBytes > 0 ? (double)UsedBytes * 100.0 / (double)TotalBytes : 0.0; }
        }

        public string DisplayBadge
        {
            get
            {
                if (string.IsNullOrWhiteSpace(VolumeLabel))
                {
                    return DriveLetter;
                }
                return string.Format("{0} ({1})", DriveLetter, VolumeLabel);
            }
        }

        public string SizeSummary
        {
            get
            {
                return string.Format("可用 {0} / 共 {1}", FormatBytes(FreeBytes), FormatBytes(TotalBytes));
            }
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes <= 0) return "0 B";
            string[] units = new string[] { "B", "KB", "MB", "GB", "TB" };
            double value = bytes;
            int idx = 0;
            while (value >= 1024.0 && idx < units.Length - 1)
            {
                value /= 1024.0;
                idx++;
            }
            return string.Format("{0:0.##} {1}", value, units[idx]);
        }
    }

    public class UsbDriveInfo : INotifyPropertyChanged
    {
        private bool _isSelected;

        public int DiskNumber { get; set; }
        public string FriendlyName { get; set; }
        public string BusTypeName { get; set; }
        public bool IsUsbOrRemovable { get; set; }
        public bool IsRemovableMedia { get; set; }
        public List<UsbPartitionInfo> Partitions { get; set; }

        public UsbDriveInfo()
        {
            Partitions = new List<UsbPartitionInfo>();
        }

        public bool IsSelected
        {
            get { return _isSelected; }
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    OnPropertyChanged("IsSelected");
                }
            }
        }

        public long TotalBytes
        {
            get
            {
                long sum = 0;
                for (int i = 0; i < Partitions.Count; i++) sum += Partitions[i].TotalBytes;
                return sum;
            }
        }

        public long FreeBytes
        {
            get
            {
                long sum = 0;
                for (int i = 0; i < Partitions.Count; i++) sum += Partitions[i].FreeBytes;
                return sum;
            }
        }

        public double UsedPercent
        {
            get
            {
                long total = TotalBytes;
                if (total <= 0) return 0;
                long used = total - FreeBytes;
                return (double)used * 100.0 / (double)total;
            }
        }

        public string DriveLettersText
        {
            get
            {
                List<string> letters = new List<string>();
                for (int i = 0; i < Partitions.Count; i++)
                {
                    letters.Add(Partitions[i].DisplayBadge);
                }
                return string.Join("  ·  ", letters.ToArray());
            }
        }

        public string ShortLetters
        {
            get
            {
                List<string> letters = new List<string>();
                for (int i = 0; i < Partitions.Count; i++)
                {
                    letters.Add(Partitions[i].DriveLetter);
                }
                return string.Join(", ", letters.ToArray());
            }
        }

        public string CapacityText
        {
            get
            {
                return string.Format("可用 {0} / 共 {1}",
                    UsbPartitionInfo.FormatBytes(FreeBytes),
                    UsbPartitionInfo.FormatBytes(TotalBytes));
            }
        }

        public string DeviceCategoryTag
        {
            get
            {
                if (!IsUsbOrRemovable) return BusTypeName;
                if (IsRemovableMedia) return "U盘 · " + BusTypeName;
                return "移动硬盘 · " + BusTypeName;
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged(string name)
        {
            PropertyChangedEventHandler handler = PropertyChanged;
            if (handler != null) handler(this, new PropertyChangedEventArgs(name));
        }
    }

    public class OccupyingProcessInfo : INotifyPropertyChanged
    {
        private bool _isSelectedForKill;
        private bool _isExpanded;

        public int Pid { get; set; }
        public string ProcessName { get; set; }
        public string DisplayName { get; set; }
        public string ExecutablePath { get; set; }
        public string WindowTitle { get; set; }
        public bool IsExplorer { get; set; }
        public bool IsSystemCritical { get; set; }
        public bool HasExplorerWindowsOnly { get; set; }
        public ImageSource Icon { get; set; }
        public ObservableCollection<LockItem> Locks { get; set; }

        public OccupyingProcessInfo()
        {
            Locks = new ObservableCollection<LockItem>();
        }

        public bool IsSelectedForKill
        {
            get { return _isSelectedForKill; }
            set
            {
                if (_isSelectedForKill != value)
                {
                    _isSelectedForKill = value;
                    OnPropertyChanged("IsSelectedForKill");
                }
            }
        }

        public bool IsExpanded
        {
            get { return _isExpanded; }
            set
            {
                if (_isExpanded != value)
                {
                    _isExpanded = value;
                    OnPropertyChanged("IsExpanded");
                }
            }
        }

        public string PidText
        {
            get { return string.Format("PID {0}", Pid); }
        }

        public string LockCountText
        {
            get { return string.Format("{0} 项占用", Locks.Count); }
        }

        public string PrimaryLockPreview
        {
            get
            {
                if (Locks.Count == 0) return string.Empty;
                if (Locks.Count == 1) return Locks[0].Path;
                return string.Format("{0}  (+{1} 项)", Locks[0].Path, Locks.Count - 1);
            }
        }

        public string SubtitleText
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(WindowTitle))
                {
                    return string.Format("{0}.exe  ·  {1}", ProcessName, WindowTitle);
                }
                if (!string.IsNullOrWhiteSpace(ExecutablePath))
                {
                    return string.Format("{0}.exe  ·  {1}", ProcessName, ExecutablePath);
                }
                return ProcessName + ".exe";
            }
        }

        public string RiskBadgeText
        {
            get
            {
                if (IsExplorer) return "资源管理器";
                if (IsSystemCritical) return "系统关键进程";
                return string.Empty;
            }
        }

        public bool ShowRiskBadge
        {
            get { return IsExplorer || IsSystemCritical; }
        }

        public string RiskBadgeBackground
        {
            get
            {
                if (IsExplorer) return "#FEF3C7";
                if (IsSystemCritical) return "#FEE2E2";
                return "Transparent";
            }
        }

        public string RiskBadgeForeground
        {
            get
            {
                if (IsExplorer) return "#B45309";
                if (IsSystemCritical) return "#B91C1C";
                return "#475569";
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged(string name)
        {
            PropertyChangedEventHandler handler = PropertyChanged;
            if (handler != null) handler(this, new PropertyChangedEventArgs(name));
        }
    }

    public class ScanResult
    {
        public List<OccupyingProcessInfo> Processes { get; set; }
        public int TotalHandlesInspected { get; set; }
        public int AccessDeniedProcesses { get; set; }
        public int TimedOutHandles { get; set; }
        public long ElapsedMilliseconds { get; set; }
        public bool IsElevated { get; set; }
        public string ErrorMessage { get; set; }

        public ScanResult()
        {
            Processes = new List<OccupyingProcessInfo>();
        }
    }

    public class OperationResult
    {
        public bool Success { get; set; }
        public string Message { get; set; }
        public string Detail { get; set; }

        public static OperationResult Ok(string message, string detail = null)
        {
            return new OperationResult { Success = true, Message = message, Detail = detail };
        }

        public static OperationResult Fail(string message, string detail = null)
        {
            return new OperationResult { Success = false, Message = message, Detail = detail };
        }
    }
}
