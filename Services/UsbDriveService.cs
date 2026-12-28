using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using UsbGuard.Models;
using UsbGuard.Native;

namespace UsbGuard.Services
{
    public class UsbDriveService
    {
        public List<UsbDriveInfo> GetDrives(bool includeFixedNonUsb)
        {
            Dictionary<string, UsbDriveInfo> grouped = new Dictionary<string, UsbDriveInfo>(StringComparer.OrdinalIgnoreCase);

            DriveInfo[] allDrives;
            try
            {
                allDrives = DriveInfo.GetDrives();
            }
            catch
            {
                return new List<UsbDriveInfo>();
            }

            for (int i = 0; i < allDrives.Length; i++)
            {
                DriveInfo di = allDrives[i];
                if (di.DriveType == DriveType.Network || di.DriveType == DriveType.NoRootDirectory || di.DriveType == DriveType.CDRom)
                {
                    continue;
                }

                string rootPath = di.Name; // e.g. "E:\\"
                if (string.IsNullOrEmpty(rootPath) || rootPath.Length < 2)
                {
                    continue;
                }

                string driveLetter = rootPath.Substring(0, 2).ToUpperInvariant(); // e.g. "E:"

                StorageMeta meta = QueryStorageMeta(driveLetter);
                bool isUsbOrRemovable = IsUsbBus(meta.BusType) || meta.RemovableMedia || di.DriveType == DriveType.Removable;

                if (!includeFixedNonUsb && !isUsbOrRemovable)
                {
                    continue;
                }

                string volumeLabel = string.Empty;
                string fileSystem = string.Empty;
                long totalBytes = 0;
                long freeBytes = 0;

                try
                {
                    if (di.IsReady)
                    {
                        volumeLabel = di.VolumeLabel;
                        fileSystem = di.DriveFormat;
                        totalBytes = di.TotalSize;
                        freeBytes = di.AvailableFreeSpace;
                    }
                }
                catch
                {
                    // Drive may be unformatted or temporarily busy
                }

                string ntPath = QueryNtDevicePath(driveLetter);

                UsbPartitionInfo part = new UsbPartitionInfo
                {
                    DriveLetter = driveLetter,
                    RootPath = rootPath,
                    VolumeLabel = volumeLabel,
                    FileSystem = fileSystem,
                    TotalBytes = totalBytes,
                    FreeBytes = freeBytes,
                    NtDevicePath = ntPath,
                    DiskNumber = meta.DiskNumber
                };

                string groupKey = meta.DiskNumber >= 0
                    ? "DISK_" + meta.DiskNumber.ToString()
                    : "DRIVE_" + driveLetter;

                UsbDriveInfo group;
                if (!grouped.TryGetValue(groupKey, out group))
                {
                    string friendlyName = BuildFriendlyName(meta, driveLetter, volumeLabel, isUsbOrRemovable);
                    group = new UsbDriveInfo
                    {
                        DiskNumber = meta.DiskNumber,
                        FriendlyName = friendlyName,
                        BusTypeName = GetBusTypeName(meta.BusType, di.DriveType),
                        IsUsbOrRemovable = isUsbOrRemovable,
                        IsRemovableMedia = meta.RemovableMedia || di.DriveType == DriveType.Removable
                    };
                    grouped[groupKey] = group;
                }

                group.Partitions.Add(part);
            }

            List<UsbDriveInfo> result = new List<UsbDriveInfo>(grouped.Values);

            for (int i = 0; i < result.Count; i++)
            {
                result[i].Partitions.Sort(delegate(UsbPartitionInfo a, UsbPartitionInfo b)
                {
                    return string.Compare(a.DriveLetter, b.DriveLetter, StringComparison.OrdinalIgnoreCase);
                });
            }

            result.Sort(delegate(UsbDriveInfo a, UsbDriveInfo b)
            {
                if (a.IsUsbOrRemovable != b.IsUsbOrRemovable)
                {
                    return a.IsUsbOrRemovable ? -1 : 1;
                }
                string la = a.Partitions.Count > 0 ? a.Partitions[0].DriveLetter : string.Empty;
                string lb = b.Partitions.Count > 0 ? b.Partitions[0].DriveLetter : string.Empty;
                return string.Compare(la, lb, StringComparison.OrdinalIgnoreCase);
            });

            return result;
        }

        public static string QueryNtDevicePath(string driveLetter)
        {
            StringBuilder sb = new StringBuilder(512);
            uint len = NativeMethods.QueryDosDeviceW(driveLetter, sb, (uint)sb.Capacity);
            if (len > 0)
            {
                string raw = sb.ToString();
                int nulIdx = raw.IndexOf('\0');
                if (nulIdx >= 0) raw = raw.Substring(0, nulIdx);
                return raw;
            }
            return string.Empty;
        }

        public static uint FindPhysicalDiskDevInst(int targetDiskNumber)
        {
            if (targetDiskNumber < 0) return 0;

            Guid diskGuid = NativeMethods.GUID_DEVINTERFACE_DISK;
            IntPtr hDevInfo = NativeMethods.SetupDiGetClassDevsW(
                ref diskGuid,
                null,
                IntPtr.Zero,
                NativeMethods.DIGCF_PRESENT | NativeMethods.DIGCF_DEVICEINTERFACE);

            if (hDevInfo == NativeMethods.INVALID_HANDLE_VALUE || hDevInfo == IntPtr.Zero)
            {
                return 0;
            }

            try
            {
                uint index = 0;
                while (true)
                {
                    NativeMethods.SP_DEVICE_INTERFACE_DATA ifData = new NativeMethods.SP_DEVICE_INTERFACE_DATA();
                    ifData.cbSize = (uint)Marshal.SizeOf(typeof(NativeMethods.SP_DEVICE_INTERFACE_DATA));

                    if (!NativeMethods.SetupDiEnumDeviceInterfaces(hDevInfo, IntPtr.Zero, ref diskGuid, index, ref ifData))
                    {
                        break;
                    }
                    index++;

                    uint requiredSize = 0;
                    NativeMethods.SP_DEVINFO_DATA devInfo = new NativeMethods.SP_DEVINFO_DATA();
                    devInfo.cbSize = (uint)Marshal.SizeOf(typeof(NativeMethods.SP_DEVINFO_DATA));

                    NativeMethods.SetupDiGetDeviceInterfaceDetailW(
                        hDevInfo, ref ifData, IntPtr.Zero, 0, out requiredSize, ref devInfo);

                    if (requiredSize == 0) continue;

                    IntPtr detailBuffer = Marshal.AllocHGlobal((int)requiredSize);
                    try
                    {
                        // On 64-bit Windows, cbSize of SP_DEVICE_INTERFACE_DETAIL_DATA_W is 8; on 32-bit it is 6.
                        int cbSize = IntPtr.Size == 8 ? 8 : 6;
                        Marshal.WriteInt32(detailBuffer, cbSize);

                        devInfo = new NativeMethods.SP_DEVINFO_DATA();
                        devInfo.cbSize = (uint)Marshal.SizeOf(typeof(NativeMethods.SP_DEVINFO_DATA));

                        if (!NativeMethods.SetupDiGetDeviceInterfaceDetailW(
                            hDevInfo, ref ifData, detailBuffer, requiredSize, out requiredSize, ref devInfo))
                        {
                            continue;
                        }

                        // DevicePath starts at offset 4 (after DWORD cbSize)
                        IntPtr pathPtr = new IntPtr(detailBuffer.ToInt64() + 4);
                        string devicePath = Marshal.PtrToStringUni(pathPtr);
                        if (string.IsNullOrEmpty(devicePath)) continue;

                        int diskNum = QueryDeviceNumberByPath(devicePath);
                        if (diskNum == targetDiskNumber)
                        {
                            return devInfo.DevInst;
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(detailBuffer);
                    }
                }
            }
            finally
            {
                NativeMethods.SetupDiDestroyDeviceInfoList(hDevInfo);
            }

            return 0;
        }

        public static uint FindRemovableParentDevInst(uint diskDevInst)
        {
            if (diskDevInst == 0) return 0;

            uint current = diskDevInst;
            for (int depth = 0; depth < 6; depth++)
            {
                uint caps = GetDevNodeCapabilities(current);
                if ((caps & NativeMethods.CM_DEVCAP_REMOVABLE) != 0 ||
                    (caps & NativeMethods.CM_DEVCAP_EJECTSUPPORTED) != 0)
                {
                    return current;
                }

                uint parent;
                if (NativeMethods.CM_Get_Parent(out parent, current, 0) != NativeMethods.CR_SUCCESS || parent == 0)
                {
                    break;
                }
                current = parent;
            }

            // Fallback to immediate parent of disk node (typically USBSTOR device)
            uint directParent;
            if (NativeMethods.CM_Get_Parent(out directParent, diskDevInst, 0) == NativeMethods.CR_SUCCESS && directParent != 0)
            {
                return directParent;
            }
            return diskDevInst;
        }

        private static uint GetDevNodeCapabilities(uint devInst)
        {
            uint regType;
            uint size = 4;
            IntPtr buf = Marshal.AllocHGlobal(4);
            try
            {
                uint cr = NativeMethods.CM_Get_DevNode_Registry_PropertyW(
                    devInst, NativeMethods.CM_DRP_CAPABILITIES, out regType, buf, ref size, 0);
                if (cr == NativeMethods.CR_SUCCESS)
                {
                    return (uint)Marshal.ReadInt32(buf);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
            return 0;
        }

        private static bool IsUsbBus(uint busType)
        {
            // STORAGE_BUS_TYPE:
            // 4 = BusType1394, 7 = BusTypeUsb, 12 = BusTypeSd, 13 = BusTypeMmc, 15 = BusTypeFileBackedVirtual
            return busType == 7 || busType == 12 || busType == 13 || busType == 4;
        }

        private static string GetBusTypeName(uint busType, DriveType driveType)
        {
            switch (busType)
            {
                case 7: return "USB";
                case 12: return "SD";
                case 13: return "MMC";
                case 4: return "1394";
                case 17: return "NVMe";
                case 11: return "SATA";
                case 8: return "RAID";
                case 3: return "ATA";
                case 1: return "SCSI";
                case 10: return "SAS";
                case 15: return "虚拟磁盘";
                default:
                    return driveType == DriveType.Removable ? "可移动存储" : "本地磁盘";
            }
        }

        private static string BuildFriendlyName(StorageMeta meta, string driveLetter, string volumeLabel, bool isUsb)
        {
            string combined = string.Empty;
            if (!string.IsNullOrWhiteSpace(meta.VendorId) && !string.IsNullOrWhiteSpace(meta.ProductId))
            {
                if (meta.ProductId.IndexOf(meta.VendorId, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    combined = meta.ProductId;
                }
                else
                {
                    combined = meta.VendorId + " " + meta.ProductId;
                }
            }
            else if (!string.IsNullOrWhiteSpace(meta.ProductId))
            {
                combined = meta.ProductId;
            }
            else if (!string.IsNullOrWhiteSpace(meta.VendorId))
            {
                combined = meta.VendorId;
            }

            if (!string.IsNullOrWhiteSpace(combined))
            {
                return combined.Trim();
            }

            if (!string.IsNullOrWhiteSpace(volumeLabel))
            {
                return volumeLabel.Trim();
            }

            return isUsb ? ("USB 存储设备 (" + driveLetter + ")") : ("本地磁盘 (" + driveLetter + ")");
        }

        private class StorageMeta
        {
            public int DiskNumber = -1;
            public uint BusType = 0;
            public bool RemovableMedia = false;
            public string VendorId = string.Empty;
            public string ProductId = string.Empty;
        }

        private static StorageMeta QueryStorageMeta(string driveLetter)
        {
            StorageMeta meta = new StorageMeta();
            string devicePath = @"\\.\" + driveLetter;

            IntPtr hDevice = NativeMethods.CreateFileW(
                devicePath,
                0, // metadata-only query: no admin rights needed and does not lock volume
                NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE | NativeMethods.FILE_SHARE_DELETE,
                IntPtr.Zero,
                NativeMethods.OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (hDevice == NativeMethods.INVALID_HANDLE_VALUE || hDevice == IntPtr.Zero)
            {
                return meta;
            }

            try
            {
                // 1. IOCTL_STORAGE_GET_DEVICE_NUMBER
                meta.DiskNumber = QueryDeviceNumberFromHandle(hDevice);

                // 2. IOCTL_STORAGE_QUERY_PROPERTY (StorageDeviceProperty = 0, PropertyStandardQuery = 0)
                NativeMethods.STORAGE_PROPERTY_QUERY query = new NativeMethods.STORAGE_PROPERTY_QUERY();
                query.PropertyId = 0;
                query.QueryType = 0;
                query.AdditionalParameters = new byte[1];

                int querySize = Marshal.SizeOf(typeof(NativeMethods.STORAGE_PROPERTY_QUERY));
                IntPtr queryPtr = Marshal.AllocHGlobal(querySize);
                const int outBufSize = 1024;
                IntPtr outPtr = Marshal.AllocHGlobal(outBufSize);

                try
                {
                    Marshal.StructureToPtr(query, queryPtr, false);
                    uint bytesReturned;
                    if (NativeMethods.DeviceIoControl(
                        hDevice,
                        NativeMethods.IOCTL_STORAGE_QUERY_PROPERTY,
                        queryPtr,
                        (uint)querySize,
                        outPtr,
                        outBufSize,
                        out bytesReturned,
                        IntPtr.Zero))
                    {
                        NativeMethods.STORAGE_DEVICE_DESCRIPTOR desc =
                            (NativeMethods.STORAGE_DEVICE_DESCRIPTOR)Marshal.PtrToStructure(
                                outPtr, typeof(NativeMethods.STORAGE_DEVICE_DESCRIPTOR));

                        meta.BusType = desc.BusType;
                        meta.RemovableMedia = desc.RemovableMedia;
                        meta.VendorId = ReadAsciiAtOffset(outPtr, desc.VendorIdOffset, bytesReturned);
                        meta.ProductId = ReadAsciiAtOffset(outPtr, desc.ProductIdOffset, bytesReturned);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(queryPtr);
                    Marshal.FreeHGlobal(outPtr);
                }
            }
            finally
            {
                NativeMethods.CloseHandle(hDevice);
            }

            return meta;
        }

        private static int QueryDeviceNumberByPath(string devicePath)
        {
            IntPtr hDevice = NativeMethods.CreateFileW(
                devicePath,
                0,
                NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE | NativeMethods.FILE_SHARE_DELETE,
                IntPtr.Zero,
                NativeMethods.OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (hDevice == NativeMethods.INVALID_HANDLE_VALUE || hDevice == IntPtr.Zero)
            {
                return -1;
            }

            try
            {
                return QueryDeviceNumberFromHandle(hDevice);
            }
            finally
            {
                NativeMethods.CloseHandle(hDevice);
            }
        }

        private static int QueryDeviceNumberFromHandle(IntPtr hDevice)
        {
            int size = Marshal.SizeOf(typeof(NativeMethods.STORAGE_DEVICE_NUMBER));
            IntPtr outPtr = Marshal.AllocHGlobal(size);
            try
            {
                uint returned;
                if (NativeMethods.DeviceIoControl(
                    hDevice,
                    NativeMethods.IOCTL_STORAGE_GET_DEVICE_NUMBER,
                    IntPtr.Zero,
                    0,
                    outPtr,
                    (uint)size,
                    out returned,
                    IntPtr.Zero))
                {
                    NativeMethods.STORAGE_DEVICE_NUMBER num =
                        (NativeMethods.STORAGE_DEVICE_NUMBER)Marshal.PtrToStructure(
                            outPtr, typeof(NativeMethods.STORAGE_DEVICE_NUMBER));
                    return (int)num.DeviceNumber;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(outPtr);
            }
            return -1;
        }

        private static string ReadAsciiAtOffset(IntPtr basePtr, uint offset, uint totalBytes)
        {
            if (offset == 0 || offset >= totalBytes) return string.Empty;

            List<byte> bytes = new List<byte>();
            for (uint pos = offset; pos < totalBytes; pos++)
            {
                byte b = Marshal.ReadByte(basePtr, (int)pos);
                if (b == 0) break;
                bytes.Add(b);
            }

            if (bytes.Count == 0) return string.Empty;
            string s = Encoding.ASCII.GetString(bytes.ToArray());
            return s.Trim();
        }
    }
}
