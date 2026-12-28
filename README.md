# USBGuard — U盘 / 移动硬盘占用检测与安全弹出工具

一款轻量级 Windows 原生桌面工具（C# / WPF，单文件可执行程序，无需安装运行库），用于解决“无法安全移除硬件 / 设备正在使用中”的问题。

## 直接下载使用

👉 前往 **[Releases 最新版本](https://github.com/yexueshenghan/UsbGuard/releases/latest)** 直接下载 **`UsbGuard.exe`**，双击即可运行（支持 Windows 10 / 11 64位，免安装）。

## 核心功能

- **精准识别 U盘 与 移动硬盘**：通过底层 `IOCTL_STORAGE_QUERY_PROPERTY` 读取总线类型（USB / SD / MMC），既支持普通可移动 U盘，也能准确识别被 Windows 标记为“本地固定磁盘”的移动 SSD / 移动硬盘，并自动按物理设备聚合多分区（例如同一块移动硬盘上的 `E:`、`F:` 分区）。
- **多层深度占用检测**：
  - **系统内核句柄扫描**（`NtQuerySystemInformation` + 独立超时守护线程防死锁）：检出打开的文件、目录句柄与工作目录（CWD）占用。
  - **运行程序与加载模块扫描**：检出直接从 U盘/移动硬盘 启动的便携程序与加载的 DLL。
  - **资源管理器窗口检测**：通过 Shell COM 接口识别正在浏览该磁盘的文件夹窗口。
- **精细化进程处理**：
  - 支持点击任意进程右侧的 **「结束进程」** 单独终结。
  - 针对 `explorer.exe` 提供 **「关闭占用窗口」** 无感释放功能（只关闭指向该磁盘的文件夹窗口，不闪烁桌面和任务栏）。
  - 自动标记系统关键进程并默认取消勾选，防止误杀。
- **一键终结并安全弹出**：
  - 自动关闭相关资源管理器窗口、终结已勾选的占用进程、刷新缓存并调用 Windows 原生即插即用安全移除接口（`CM_Request_Device_EjectW`）安全弹出设备。
- **USB 热插拔实时监听 & 管理员一键提权**：插拔设备自动刷新，点击右上角状态栏可一键以管理员身份重启以检测高权限/系统服务占用。

## 从源码编译

仓库地址：<https://github.com/yexueshenghan/UsbGuard>

无需安装 Visual Studio，在 Windows 上直接运行项目内置脚本即可使用系统自带的 MSBuild 编译生成 `bin\UsbGuard.exe`：

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

## 同步更新到 GitHub

每次修改代码后，可运行一键构建并同步脚本：

```powershell
powershell -ExecutionPolicy Bypass -File .\sync-github.ps1 -Message "你的更新说明"
```
