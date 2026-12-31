# 开发与打包

[返回首页](../README.md) · [使用指南](guide.md) · [网络与隐私](network-and-data.md)

## 从源码运行

需要能编译 `net10.0` 的 .NET SDK，建议使用 .NET 10 SDK。首次还原依赖需要访问 NuGet。Linux 需要图形桌面、X11 或 XWayland 和中文字体。以下命令均在仓库根目录运行。

**建议为开发实例指定独立的 `CIM_DATA_DIR`。** Windows 源码版会读取资料定位记录，默认可能打开日常使用的资料。请勿用旧版写入日常资料。以下命令在 PowerShell 中为开发实例指定独立目录。

```powershell
$env:CIM_DATA_DIR = Join-Path $env:TEMP 'CIM-dev-a'
dotnet build CIM.sln -c Release
dotnet run --project src/CIM.Desktop -c Release --no-build
```

每个新的空资料目录会生成独立的设备身份，同一目录一次只允许一个实例。模拟第二台设备时，在另一个 PowerShell 窗口运行以下命令。两个实例都会使用真实的局域网发现协议。

```powershell
$env:CIM_DATA_DIR = Join-Path $env:TEMP 'CIM-dev-b'
dotnet run --project src/CIM.Desktop -c Release --no-build
```

macOS 和 Linux 可先执行 `export CIM_DATA_DIR="$(mktemp -d)"`，再运行上面的两条 `dotnet` 命令。常规开发环境和显式设置 `CIM_DATA_DIR` 的实例不会写入 Windows 登录启动项。指定资料目录后，默认收发位置为该目录的 `Files/`。

## 项目结构

| 路径 | 职责 |
| --- | --- |
| [src/CIM.Core](../src/CIM.Core) | 设备、联系人、群聊、文件传输、会议、白板和协议规则。只依赖 .NET 基础库 |
| [src/CIM.Infrastructure](../src/CIM.Infrastructure) | 局域网发现、TCP/TLS、设备证书、SQLite、升级校验和媒体适配 |
| [src/CIM.Desktop](../src/CIM.Desktop) | Avalonia 桌面程序、会话和会议界面、媒体预览、系统托盘及远程协助 |
| [tests/CIM.Tests](../tests/CIM.Tests) | 可执行的回归测试入口，含多节点网络测试和 Avalonia 无头界面测试 |
| [tools/CIM.Release](../tools/CIM.Release) | Windows 更新清单的签名、本地验证和 GitHub 发布验证 |
| [packaging/windows](../packaging/windows) | NSIS 安装器和安装界面资源 |
| [scripts](../scripts) | 自包含发布、安装包构建、校验和归档 |

桌面入口通过 `LanClient.Create` 组装 `ChatNode`。界面用 `IChatHistory` 查询本机记录，用 `ChatNode` 执行操作。核心层通过 `IPeerDiscovery`、`IPeerTransport` 和 `IChatStore` 使用基础设施。

三段版本号和公共编译设置见 [Directory.Build.props](../Directory.Build.props)，依赖包版本见 [Directory.Packages.props](../Directory.Packages.props)。产品图标见[图标源文件与生成说明](brand.md)。

### Windows 资料与附件

[Program.cs](../src/CIM.Desktop/Program.cs) 在启动网络之前调用 [DesktopProfile.Open](../src/CIM.Infrastructure/Storage/DesktopProfile.cs)。Windows 自包含版未指定 `CIM_DATA_DIR` 时，使用安装目录下的 `Data\<当前账户 SID>\`。程序目录中运行的已发布副本也可能触发迁移。源码版在没有位置记录时使用 `%LOCALAPPDATA%\CIM\Lan`，存在 `profile-location.json` 时沿用其指向的资料。显式指定 `CIM_DATA_DIR` 会跳过上述逻辑。

首次迁移会锁定旧目录，在 `Data` 中建立仅当前账户与系统可访问的临时目录。[ProfileImport.cs](../src/CIM.Infrastructure/Storage/ProfileImport.cs) 通过 SQLite 在线备份接口复制含已提交 WAL 记录的数据库，复制证书、设置和内部附件，更新副本中指向资料目录内部的路径。外部自选目录和旧安装目录的 `Files\<设备 ID 前 12 位>` 保持原位。校验数据库和设备身份后，程序写入 `profile-ready.json`，将临时目录重命名为目标目录，再更新旧目录中的定位记录。

只有尚未选定安装版资料、首次创建目录遇到权限不足且旧资料通过检查时，才会提示并继续使用旧位置。已完成迁移后，若定位记录与目标目录、证书或访问权限不符，程序会停止启动。更换安装位置会从上一次的有效目录复制。升级和卸载保留资料，手工清理前请参阅[备份与清理](network-and-data.md#备份与清理)。

[ArchiveLocations.cs](../src/CIM.Core/Chat/ArchiveLocations.cs) 管理收发目录，在资料目录的 `file-locations.json` 中记录用户选择及历史目录。切换位置只影响新文件。[AutoReceive.cs](../src/CIM.Core/Chat/AutoReceive.cs) 根据持久化的待接收记录恢复任务。掉线或异常退出后，对方上线时最多自动重试两次，每次从头下载。取消任务会清除该记录。

### 好友协助协议

双方在私聊会议握手时协商 `AttendedControl`。仅在双方互为好友且 Windows 共享方已产生画面时，才会通知观看方可以申请。Windows、macOS 和 Linux 均可发起申请。群会议和未协商此能力的旧客户端仍可正常观看。

[MeetingControl.cs](../src/CIM.Core/Meetings/MeetingControl.cs) 将授权绑定到当前会议、双向 TLS 连接、对方设备和本次共享。控制消息不经过会议转发。共享方为每次确认生成本地标识，批准时再生成独立的授权标识。接收端检查授权、序号、时间戳和[输入白名单](../src/CIM.Core/Meetings/RemoteInput.cs)，拒绝重复或过期的输入。

申请 30 秒后过期，30 秒内最多弹出 3 次申请。授权最多持续 10 分钟。连续 60 秒无控制输入、画面中断 4 秒或控制心跳中断 4 秒，都会使授权失效。

[SharingToolbar.cs](../src/CIM.Desktop/Views/SharingToolbar.cs) 在共享方本机确认当前应用窗口，注册紧急停止键并持续显示停止入口。[WindowsAssistance.cs](../src/CIM.Desktop/Views/WindowsAssistance.cs) 只处理获准窗口的常用按键和鼠标事件，窗口或前台状态变化会撤销控制。操作流程见[好友远程协助](guide.md#好友远程协助)。

### 媒体预览

Windows x64 的[视频封面和播放器](../src/CIM.Desktop/Views/VideoPlayer.cs) 通过 LibVLCSharp 3.10.2 动态加载 VideoLAN.LibVLC.Windows 3.0.24。[LocalVideo.cs](../src/CIM.Desktop/Views/LocalVideo.cs) 检查本机路径和媒体结构，随后将打开的文件流交给 `StreamMediaInput`。支持 MP4、M4V、MOV、MKV、WebM 和 AVI。封面解码关闭声音。图片及 GIF 使用 SkiaSharp，Windows 音频消息沿用系统媒体组件。

[VideoRuntime.targets](../src/CIM.Desktop/VideoRuntime.targets) 列出随包分发的 x64 动态库和插件，限定本地流输入，排除网络地址处理、播放列表和脚本组件。打包时保留 `libvlc/win-x64/` 的目录结构，以及 `libvlc/` 下的 [VideoLAN.txt](../packaging/windows/VideoLAN.txt) 和 [LGPL-2.1.txt](../packaging/windows/LGPL-2.1.txt)。组件来源和对应源码地址见 VideoLAN.txt。

## 运行回归测试

```sh
dotnet run --project tests/CIM.Tests -c Release
```

测试入口在 [Program.cs](../tests/CIM.Tests/Program.cs)，断言失败会使进程以非零状态退出。测试使用临时资料目录和端口。运行环境需要允许本机套接字通信及 UDP 广播、组播。

- 存储与聊天覆盖 SQLite 快照、并发写入、设备发现、双向 TLS、多节点收发、好友与群成员校验、自动接收、取消与重试、重启恢复。
- [ProfileMigrationTests.cs](../tests/CIM.Tests/ProfileMigrationTests.cs) 在临时目录验证资料锁、Windows 迁移、旧路径和自选目录保留、身份核对、重复升级以及缺少权限或资料损坏时的行为。
- 会议测试用三台模拟设备传输合成 JPEG，并在演示者上行和主持人向观看者转发的链路上分别注入延迟，检查白板同步、降档和恢复。传输测试使用预编码画面，实际录屏性能还受硬件和桌面内容影响。
- [MeetingControlTests.cs](../tests/CIM.Tests/MeetingControlTests.cs) 用内存连接和模拟时钟检查授权、撤销、断线、超时与旧事件隔离。[AssistanceTests.cs](../tests/CIM.Tests/AssistanceTests.cs) 用模拟窗口验证坐标、按键和前台窗口限制。测试不会向真实应用发送输入。
- 媒体测试检查图片与动图解码、视频容器及 MP3、WAV、M4A 文件结构。测试使用合成数据，不录屏、不开启麦克风。更新测试验证清单、版本和安装包。桌面测试用 Avalonia 无头环境驱动界面。

只跑桌面测试并生成预览图时，可在 PowerShell 中指定输出目录。预览使用测试数据。

```powershell
$env:CIM_PREVIEW_DIR = Join-Path (Get-Location).Path 'artifacts/preview'
dotnet run --project tests/CIM.Tests -c Release -- --desktop
```

## 构建可分发程序

发布脚本使用 Python 3 标准库和 `dotnet publish`。程序以多文件、自包含方式发布，保留启动器、.NET 运行时、原生库和应用依赖。用户运行 CIM 不需要 Python 或单独安装 .NET。

### Linux 与 macOS

```sh
python scripts/publish.py linux-x64 osx-x64 osx-arm64
```

可以只传一个目标。脚本在 `artifacts/<目标平台>/` 下保留完整程序目录，并在 `artifacts/` 下生成对应归档。

| 目标 | v1.1.7 输出文件 | 入口 |
| --- | --- | --- |
| `linux-x64` | `CIM-1.1.7-linux-x64.tar.gz` | 解压到空目录后运行 `./CIM.Desktop` |
| `osx-x64` | `CIM-1.1.7-osx-x64.zip` | Intel 版 `CIM.app` |
| `osx-arm64` | `CIM-1.1.7-osx-arm64.zip` | Apple 芯片版 `CIM.app` |

脚本会核对目标平台、版本和运行时依赖，并为归档内的启动器保留可执行权限。请在目标平台验证启动和局域网通信。当前 macOS 包未经 Apple 公证。

### 本地构建 Windows 安装包

本地开发无需正式发布私钥。在 Windows 上先生成完整程序目录，再用 NSIS 构建安装向导。

```powershell
python scripts/publish.py win-x64
$version = ([xml](Get-Content -LiteralPath ./Directory.Build.props -Raw)).Project.PropertyGroup.Version
./scripts/build-exe.ps1 -Version $version -PublishDirectory ./artifacts/win-x64 -OutputDirectory ./artifacts/local
```

程序目录的入口为 `artifacts/win-x64/CIM.Desktop.exe`。安装包在 `artifacts/local/`。构建脚本首次使用时会下载 NSIS 并核对编译器压缩包的 SHA-256。下载或还原依赖可能需要联网，安装器运行时可离线。

## 维护者发布正式版

由持有原发布密钥的 Windows 账户执行。私钥由 Windows 当前用户的 DPAPI 保护，保存在 `%LOCALAPPDATA%\CIM\ReleaseKeys\release-v1.dpapi`。公钥 [release-public.pem](../src/CIM.Infrastructure/Updates/release-public.pem) 嵌入客户端。请勿提交私钥、用户资料目录或本机证书。

1. 在 `Directory.Build.props` 调高版本号，同步 README 中的固定版本和下载链接。以下示例使用 `1.1.7`。
2. 从仓库根目录运行发布脚本。仅生成 Windows 版时省略 `-AllPlatforms`。有 7-Zip 时，可加 `-SevenZip 'C:\Program Files\7-Zip\7z.exe'`，对照发布目录逐文件校验安装包、运行时依赖和权限声明。该验证不会启动安装向导。

   ```powershell
   ./scripts/release-windows.ps1 -AllPlatforms
   ```

3. 脚本会编译、执行回归测试、构建 Windows 安装程序、签署并验证更新清单，按需生成其他平台归档，最后写出校验值。检查 `artifacts/windows/1.1.7/` 中的六个发布文件。

   ```text
   CIM-1.1.7-win-x64-Setup.exe
   CIM-1.1.7-linux-x64.tar.gz
   CIM-1.1.7-osx-arm64.zip
   CIM-1.1.7-osx-x64.zip
   latest-exe.json
   SHA256SUMS.txt
   ```

4. 构建脚本只准备本地文件。创建 GitHub Release 时使用与清单一致的标签，例如 `v1.1.7`。将六个文件作为附件上传，核对完毕后发布为最新正式版。客户端从 [最新正式发布](https://github.com/ProCheng/CIM/releases/latest) 获取 `latest-exe.json`，并从签名版本对应的标签下载 Windows 安装程序。
5. 用下方命令先验证本地清单和安装程序，再检查已发布的最新正式版。最后一个参数模拟较早的已安装版本。在线检查在有新版时会下载安装包、验证并丢弃临时文件，不执行安装程序。

   ```powershell
   dotnet run --project tools/CIM.Release -c Release -- verify ./artifacts/windows/1.1.7/CIM-1.1.7-win-x64-Setup.exe 1.1.6
   dotnet run --project tools/CIM.Release -c Release -- check 1.1.6
   ```

`latest-exe.json` 的签名涵盖版本、Windows 安装包名称、文件长度和 SHA-256。安装程序本身没有 Windows Authenticode 签名。其他平台使用手动更新，下载文件可按[校验说明](network-and-data.md#核对下载文件)核对。
