# 开发与打包

[返回首页](../README.md) · [使用指南](guide.md) · [网络与隐私](network-and-data.md) · [仓库协作指南](../AGENTS.md)

CIM 是一款局域网即时通讯与协作工具。桌面和移动端共用聊天、网络与本机存储逻辑。以下命令均在仓库根目录执行。日常开发可直接[从源码运行](#从源码运行)和[运行回归测试](#运行回归测试)，无需正式发布密钥。

[项目结构](#项目结构) · [构建可分发程序](#构建可分发程序) · [维护者发布正式版](#维护者发布正式版)

## 从源码运行

安装 [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)。桌面目标框架为 `net11.0`，首次还原依赖需要访问 NuGet。Linux 还需图形桌面、X11 或 XWayland 以及中文字体。构建解决方案无需 Android 工作负载，[Android 入口单独构建](android.md#开发和验证)。

**先指定独立的 `CIM_DATA_DIR`。** Windows 源码版默认会读取资料定位记录，可能打开日常使用的聊天库。以下 PowerShell 命令为测试实例创建独立身份，收发文件默认放在该目录的 `Files/` 中。

```powershell
$env:CIM_DATA_DIR = Join-Path $env:TEMP 'CIM-dev-a'
dotnet build CIM.sln -c Release
dotnet run --project src/CIM.Desktop -c Release --no-build
```

每个资料目录同一时间只能运行一个实例。要模拟第二台设备，在另一个 PowerShell 窗口中使用不同目录。

```powershell
$env:CIM_DATA_DIR = Join-Path $env:TEMP 'CIM-dev-b'
dotnet run --project src/CIM.Desktop -c Release --no-build
```

Linux 和 macOS 可先执行 `export CIM_DATA_DIR="$(mktemp -d)"`，再运行上述 `dotnet` 命令。常规开发环境和显式指定资料目录的实例不会写入 Windows 登录启动项。两个实例都会向真实局域网发送发现消息，请在测试网络中使用合成资料。

## 项目结构

| 路径 | 主要职责 |
| --- | --- |
| [src/CIM.Core](../src/CIM.Core) | 设备、联系人、群聊、文件传输、只读共享、会议、白板和协议。只依赖 .NET 基础库 |
| [src/CIM.Infrastructure](../src/CIM.Infrastructure) | 局域网发现、TCP/TLS、证书、SQLite、资料迁移、更新校验和媒体适配 |
| [src/CIM.Desktop](../src/CIM.Desktop) | Avalonia 桌面界面、媒体预览、会议、系统托盘和远程协助 |
| [src/CIM.Mobile](../src/CIM.Mobile) | 手机与平板布局、会话交互、附件操作和设置 |
| [src/CIM.Android](../src/CIM.Android) | [Android 入口](android.md)、权限、生命周期、网络变化、文件选择、预览、通知和安装器 |
| [tests/CIM.Tests](../tests/CIM.Tests) | 核心与桌面回归，含多节点通信和 Avalonia 无头窗口 |
| [tests/CIM.Mobile.Tests](../tests/CIM.Mobile.Tests) | 手机与平板布局、手势、两节点收发和模拟平台接口 |
| [tools/CIM.Release](../tools/CIM.Release) | 三个平台的更新清单签名、本地验证和 GitHub 在线验证 |
| [packaging/windows](../packaging/windows) | NSIS 安装器和界面资源 |
| [scripts](../scripts) | 发布、安装包构建、校验和汇总 |

`LanClient.Create` 负责组装 `ChatNode`。界面通过 `IChatHistory` 读本机记录，调用 `ChatNode` 发起操作。核心通过 `IPeerDiscovery`、`IPeerTransport` 和 `IChatStore` 使用基础设施。

公共版本和编译设置见 [Directory.Build.props](../Directory.Build.props)，依赖版本见 [Directory.Packages.props](../Directory.Packages.props)。图标来源与生成步骤见[品牌说明](brand.md)。

### Windows 资料与附件

[Program.cs](../src/CIM.Desktop/Program.cs) 在启动网络前调用 [DesktopProfile.Open](../src/CIM.Infrastructure/Storage/DesktopProfile.cs)。

- 指定 `CIM_DATA_DIR` 时直接使用该目录，跳过默认定位和迁移。
- Windows 自包含版默认使用 `安装目录\Data\<当前账户 SID>\`。直接运行发布目录内的程序也可能触发迁移。
- 源码版默认读取 `%LOCALAPPDATA%\CIM\Lan`。若存在 `profile-location.json`，沿用其中记录的目录。

[ProfileImport.cs](../src/CIM.Infrastructure/Storage/ProfileImport.cs) 首先锁定旧目录，在 `Data` 下创建仅当前账户和系统可访问的临时目录。通过 SQLite 在线备份复制数据库和已提交的 WAL 记录，再复制证书、设置、内部附件并改写副本中的路径。自选目录和旧安装目录的 `Files\<设备 ID 前 12 位>` 保持原位。

验证数据库和设备身份后，写入 `profile-ready.json`，把临时目录重命名为目标目录，最后更新旧目录中的定位记录。更换安装位置时，从上一次有效目录复制。只有首次建目录权限不足、尚未选定安装版资料且旧资料检查通过时，才会提示沿用旧位置。迁移完成后，路径、证书或权限异常会阻止启动。升级和卸载保留资料，手工清理前请看[备份与清理](network-and-data.md#备份与清理)。

[ArchiveLocations.cs](../src/CIM.Core/Chat/ArchiveLocations.cs) 在 `file-locations.json` 中记录当前及历史收发目录。切换目录只影响新文件。[AutoReceive.cs](../src/CIM.Core/Chat/AutoReceive.cs) 只恢复持久化标记为待接收的任务。掉线或异常退出后，发送方重新上线时最多自动重试两次，每次从头下载。手动取消会清除标记。

SQLite 启动时用只包含发送中消息的部分索引恢复中断状态。旧库首次打开会建立索引，以后无需扫描整张历史表。重复使用相同昵称不会重写资料。

### 聊天记录和定位

[历史查询](../src/CIM.Infrastructure/Storage/ChatStore.History.cs) 使用独立的 SQLite 只读连接，按会话、消息序号和发送人定位。日期按本地自然日划分，日历按月查索引。关键词按字面匹配正文、文件名或发送人。后台最多同时运行两个查询，输入变化或关窗会取消旧请求。

| 场景 | 范围与缓存 |
| --- | --- |
| 实时消息 | 最多 6 个会话、合计 500 条。翻历史不占用实时缓存 |
| [桌面端定位](../src/CIM.Desktop/Views/HistoryNavigation.cs) | 会话首屏 50 条，搜索结果每页 24 条。定位时读取目标前后各 25 条，双向翻页最多保留 200 行 |
| [移动端查找](../src/CIM.Mobile/MobileHistory.cs)与[聊天区](../src/CIM.Mobile/ChatView.cs) | 结果和上下文分开保留。聊天区每页 32 条，最多保留 128 个气泡 |

连续检索只复用完整结果的行号。来信后补查新行，清空历史或更改备注后使缓存失效。修改时重点检查日期边界、同名消息、连续翻页、取消、草稿和来信时的阅读位置。

### 好友协助协议

双方在私聊会议握手时协商 `AttendedControl`。互为好友且 Windows 共享方已产生画面后，Windows、Linux 和 macOS 观看方才能申请控制。群会议和未协商此能力的旧客户端仍可观看。

[MeetingControl.cs](../src/CIM.Core/Meetings/MeetingControl.cs) 将授权绑定到当前会议、双向 TLS 连接、对方设备和本次共享。控制消息直达对方。共享方为每次确认生成本地标识，批准时另生成授权标识。接收端检查授权、序号、时间戳和[输入白名单](../src/CIM.Core/Meetings/RemoteInput.cs)，拒绝重复或过期输入。

申请有效期 30 秒，30 秒内最多提示 3 次。单次授权最多 10 分钟。连续 60 秒无控制输入、画面中断 4 秒或控制心跳中断 4 秒，均会撤销授权。

[SharingToolbar.cs](../src/CIM.Desktop/Views/SharingToolbar.cs) 在共享方本机确认应用窗口，注册紧急停止键并持续显示停止入口。[WindowsAssistance.cs](../src/CIM.Desktop/Views/WindowsAssistance.cs) 只向获准的前台窗口传递允许的键鼠输入。窗口或前台状态变化后撤销授权。操作步骤见[好友远程协助](guide.md#好友远程协助)。

### 媒体预览

Windows x64 的[封面与播放器](../src/CIM.Desktop/Views/VideoPlayer.cs) 使用 LibVLCSharp 3.10.2 动态加载 VideoLAN.LibVLC.Windows 3.0.24。[LocalVideo.cs](../src/CIM.Desktop/Views/LocalVideo.cs) 检查本机路径和媒体结构，[VideoStreamInput.cs](../src/CIM.Desktop/Views/VideoStreamInput.cs) 读取本机或共享流并处理跳转。支持 MP4、M4V、MOV、MKV、WebM 和 AVI。封面解码静音，图片及 GIF 用 SkiaSharp，Windows 音频消息用系统媒体组件。

[VideoRuntime.targets](../src/CIM.Desktop/VideoRuntime.targets) 列出随包分发的动态库和插件，排除网络地址、播放列表和脚本组件。保留 `libvlc/win-x64/` 结构及 `libvlc/` 下的 [VideoLAN.txt](../packaging/windows/VideoLAN.txt) 和 [LGPL-2.1.txt](../packaging/windows/LGPL-2.1.txt)。组件来源和对应源码地址见 VideoLAN.txt。

Android 的[附件操作](../src/CIM.Mobile/AttachmentActions.cs) 从私有归档复制完整文件，复用 [Android 下载适配器](../src/CIM.Android/AndroidDownloads.cs) 写入公共 Download。图片和音视频在应用内预览，其他附件交给[系统应用](../src/CIM.Android/AttachmentViewer.cs)。只有显示名和实际文件都以 `.apk` 结尾时才能提供安装选项。点按后先确认来源，再调用系统安装器。自动接收和另存完成时都不触发安装。

### 局域网文件夹

[src/CIM.Core/Sharing](../src/CIM.Core/Sharing) 处理只读目录、分页、路径与句柄核对、按需读取。目录列表和视频预览独立于聊天附件的自动接收。共享视频复用一条 TLS 连接，跳转时只请求所需范围。明确下载后最多预取四段，每段 256 KiB。停止共享会撤销本次访问权限。

### 屏幕共享

[通道协商](../src/CIM.Core/Meetings/ScreenChannel.cs) 在双向 TLS 连接中交换随机数，为收发方向分别派生分片和探测密钥。每个方向的帧号严格递增，切换共享者时也不重置。探测丢失 4 秒后退回 TCP，每 2 秒重试。双方重新确认连通后恢复 UDP。

[画面分片](../src/CIM.Core/Meetings/ScreenDatagrams.cs) 每包最多 1,350 字节，同时最多重组三帧，每组最多 8 个数据片和 1 个校验片，可恢复一个缺失片。[会议连接](../src/CIM.Core/Meetings/MeetingWire.cs) 通过 TLS 确认共享者和画面顺序，等待补帧最多 32 毫秒，缺帧也返回回执。通道可达但持续丢帧时，[ScreenPath.cs](../src/CIM.Core/Meetings/ScreenPath.cs) 临时切回 TCP，5 秒后重试 UDP。

[自适应控制](../src/CIM.Core/Meetings/ScreenFlow.cs) 根据积压时长和独立丢帧时段调整档位。短时卡顿不重复计数，持续阻塞时减少在途画面，并用平滑后的采集负载判断能否恢复。

## 运行回归测试

使用 Python 3.9 及以上版本的标准库。在仓库根目录执行。

```sh
python scripts/verify.py --docs-only
python scripts/verify.py
```

第一条离线检查本地链接、图片、标题、项目清单、目标框架和示例安装包版本。第二条还会构建 Release 并依次运行两套控制台测试。Android APK 需[另行构建和验证](android.md#开发和验证)。

[测试入口](../tests/CIM.Tests/Program.cs) 使用临时资料和端口，断言失败时返回非零状态。运行环境需允许本机套接字通信、UDP 广播和组播。按修改范围选择专项命令。

```sh
dotnet run --project tests/CIM.Tests -c Release -- --storage
dotnet run --project tests/CIM.Tests -c Release -- --history-scale
dotnet run --project tests/CIM.Tests -c Release -- --screen
dotnet run --project tests/CIM.Tests -c Release -- --desktop
dotnet run --project tests/CIM.Tests -c Release
dotnet run --project tests/CIM.Mobile.Tests -c Release
```

### 核心、存储与更新

- **存储与升级**　检查旧库索引与查询计划、SQLite 快照、并发写入和异常恢复。[资料迁移测试](../tests/CIM.Tests/ProfileMigrationTests.cs) 覆盖资料锁、设备身份、旧路径与自选目录保留、重复升级、权限不足和损坏资料。
- **联系人和传输**　[个人资料](../tests/CIM.Tests/ProfileTests.cs)与[头像互通](../tests/CIM.Tests/AvatarSyncTests.cs)覆盖同名、改名、备注查找与清空、新旧客户端发现、图片同步与移除。两端共用[头像处理](../src/CIM.Desktop/Views/AvatarImages.cs)，后台解码、校正方向、居中裁剪后编码。多节点测试检查双向 TLS、好友与群成员校验、自动接收、取消、重试和重启恢复。[传输测试](../tests/CIM.Tests/TransferPerformanceTests.cs) 检查并发、缓冲边界和错误处理。性能对比分开记录本地复制、共享保存与实际网络传输。
- **更新**　[UpdateTests.cs](../tests/CIM.Tests/UpdateTests.cs) 用临时密钥、模拟 GitHub 响应和合成文件验证三平台清单、重定向、错包拒绝、旧版兼容、下载、启动前复核及缓存清理。测试不启动安装器。

### 桌面与手机

- **长会话**　`--history-scale` 包含[长会话](../tests/CIM.Tests/HistoryScaleTests.cs)、[长列表滚动](../tests/CIM.Tests/SidebarScaleTests.cs)和[连续检索](../tests/CIM.Tests/SearchScaleTests.cs)。临时库生成 12 万条消息，无头窗口检查首屏、连续 8 页的行数与顺序、定位第 1723 条和返回最新。以数据和显示条数判定通过。
- **消息交互**　[桌面](../tests/CIM.Tests/MessageTextTests.cs)和[手机](../tests/CIM.Mobile.Tests/MessageLinkTests.cs)检查链接混排、复制原文、点击目标和长按手势。[输入框高度](../tests/CIM.Tests/ComposerResizeTests.cs)检查拖动、边距、草稿、缩窗和双击复位。[桌面附件菜单](../tests/CIM.Tests/AttachmentMenuTests.cs)检查左右键、隐藏图片名和文档路径。[提示音](../tests/CIM.Tests/SoundTests.cs)检查默认值、静音、连续收信和重启。浏览器、外部应用与声音均使用替身。
- **窗口和通知**　Windows 用真实窗口测试被覆盖、隐藏、最小化及隐藏且最小化。私聊或提及应恢复目标会话，普通群消息不唤起窗口，键盘焦点由系统决定。[Linux 窗口测试](../tests/CIM.Tests/LinuxWindowTests.cs) 检查登录、聊天、共享、八方向缩放和窗口按钮。X11 后端设置 `SystemDecorations.None`，还需在目标桌面确认没有重复标题栏，并检查拖动、双击、缩放和透明合成。
- **移动端**　[移动联测](../tests/CIM.Mobile.Tests/Program.cs)覆盖选人、发送确认、群聊和临时文件清理。[分组列表](../tests/CIM.Mobile.Tests/ContactGroupsTests.cs)检查长列表及横竖屏。[附件手势](../tests/CIM.Mobile.Tests/AttachmentActionTests.cs)检查点按预览、长按保存、APK 确认与取消，松手时不应再次触发打开。
- **Android 系统交互**　使用隔离设备检查冷、热启动接收 `ACTION_SEND` 与 `ACTION_SEND_MULTIPLE`、相册多选、拍照、返回取消、中文键盘和同签名覆盖安装。下载分别覆盖允许与拒绝通知、同名保存、失败清理、点击对应文件及缺少阅读器。三端都检查「关于」的 GitHub 图标、启动检查、手动检查和取消下载。

### 会议、协助与媒体

- [邀请弹窗](../tests/CIM.Tests/MeetingInvitationTests.cs)检查私聊与群聊范围、后台提示、加入、拒绝、过期和去重。[控制协议](../tests/CIM.Tests/MeetingControlTests.cs)与[受控窗口](../tests/CIM.Tests/AssistanceTests.cs)用模拟时钟、连接和窗口验证坐标、按键、前台限制、撤销、断线、超时及旧事件隔离，不向真实应用发送输入。
- `--screen` 包含[阻断与恢复测试](../tests/CIM.Tests/ScreenFailoverTests.cs)。三节点传输合成 JPEG，分别限制演示者上行和主持人向观看者转发的速度，检查白板、降档和恢复。预编码画面的传输结果不能代表真机录屏性能。
- Windows x64 通过 [libjpeg-turbo 3.2.2](https://github.com/libjpeg-turbo/libjpeg-turbo/blob/3.2.2/src/turbojpeg.h) 压缩采集缓冲区，解码到独立可写位图。[动态画面测试](../tests/CIM.Tests/ScreenCodecTests.cs)检查像素、尺寸、损坏帧和耗时。替换依赖时核对上游 vc-x64 发行物、[安装包校验](../scripts/test-setup.ps1)与许可。
- 媒体测试用合成素材检查图片、动图、视频容器及 MP3、WAV、M4A 结构，不录屏或开启麦克风。需要界面预览图时，在 PowerShell 中指定输出目录。

```powershell
$env:CIM_PREVIEW_DIR = Join-Path (Get-Location).Path 'artifacts/preview'
dotnet run --project tests/CIM.Tests -c Release -- --desktop
```

Windows 可把 `CIM_TEST_VIDEO` 设为数秒长的合成静音 MP4 路径，检查从聊天封面打开、暂停、跳转和重播。运行 `dotnet run --project tests/CIM.Tests -c Release -- --native-video <测试视频路径>` 可在 Win32 窗口中反复打开并检查文件释放。发布脚本检测到该变量也会运行此项。将 `CIM_TEST_SHARED_VIDEO` 指向大于 32 MiB 的静音长视频，可检查跨端按需播放、跳转与撤销。

## 构建可分发程序

发布脚本使用 Python 3 标准库和 `dotnet publish`。保留自包含的多文件目录，包括启动器、.NET 运行时、原生库和应用依赖。用户无需安装 Python 或 .NET。

### Linux 安装包和便携版

```sh
python scripts/publish.py linux-x64
python scripts/build-deb.py --output-dir artifacts/local
python scripts/build-deb.py --verify artifacts/local/CIM-2.0.1-linux-x64.deb
```

第一条生成 `artifacts/linux-x64/` 和便携归档。后两条用同一目录[构建并验证 DEB](../scripts/build-deb.py)，检查架构、依赖、权限、图标和文件内容。安装目录为 `/usr/lib/cim/`，命令入口为 `/usr/bin/cim`，桌面菜单读取 `/usr/share/applications/cim.desktop`。可在验证机用 `dpkg-deb --info` 和 `dpkg-deb --contents` 加包路径复核。安装与升级见 [Linux 使用指南](guide.md#linux-x64)。

v2.0.1 正式发布 Windows、Linux 和 Android。`publish.py` 也可单独构建 macOS 归档，保留入口的执行权限。自行构建的 macOS 包未经 Apple 公证。请在目标平台验证启动和局域网通信。

| 目标 | 输出文件 | 入口 |
| --- | --- | --- |
| `linux-x64` 安装包 | `CIM-2.0.1-linux-x64.deb` | 安装后运行 `cim` |
| `linux-x64` 便携版 | `CIM-2.0.1-linux-x64.tar.gz` | 解压到空目录后运行 `./CIM.Desktop` |
| `osx-x64` | `CIM-2.0.1-osx-x64.zip` | Intel 版 `CIM.app` |
| `osx-arm64` | `CIM-2.0.1-osx-arm64.zip` | Apple 芯片版 `CIM.app` |

### 本地构建 Windows 安装包

Windows 上先生成完整程序目录，再用 NSIS 构建安装向导。

```powershell
python scripts/publish.py win-x64
$version = ([xml](Get-Content -LiteralPath ./Directory.Build.props -Raw)).Project.PropertyGroup.Version
./scripts/build-exe.ps1 -Version $version -PublishDirectory ./artifacts/win-x64 -OutputDirectory ./artifacts/local
```

入口为 `artifacts/win-x64/CIM.Desktop.exe`，安装包在 `artifacts/local/`。首次构建会下载 NSIS 并核对编译器压缩包的 SHA-256。还原依赖可能需要联网，安装器可离线运行。

## 维护者发布正式版

使用持有原发布密钥的 Windows 账户。更新清单的私钥由当前用户的 DPAPI 保护，位于 `%LOCALAPPDATA%\CIM\ReleaseKeys\release-v1.dpapi`。客户端嵌入[发布公钥](../src/CIM.Infrastructure/Updates/release-public.pem)。Android 应用签名另用原正式密钥。私钥、密码、本机证书和用户资料不得入库。

### 准备四个发布文件

1. 修改 `Directory.Build.props` 中的三段版本号，更新首页和文档示例。同步递增 `CIM.Android.csproj` 的 `ApplicationVersion`，保留正式包名和签名。下文以 `2.0.1` 为例。
2. 在普通桌面 .NET 环境下执行 Windows 发布脚本。它会构建、运行两套测试、制作 Windows 安装包、签署并验证 Windows 清单，并按参数生成 Linux 归档和 DEB。

   ```powershell
   ./scripts/release-windows.ps1 -IncludeLinux
   ```

   只构建 Windows 时可省略 `-IncludeLinux`。可加 `-SevenZip 'C:\Program Files\7-Zip\7z.exe'` 核对安装包内容、运行时依赖和权限声明，校验时不会启动安装向导。全部通过后，脚本才从暂存目录逐个替换 `artifacts/windows/2.0.1/` 中的文件。完整桌面产物有 EXE、DEB、`.tar.gz`、`latest-exe.json` 和 `SHA256SUMS.txt`。

3. 切到 [Android 构建环境](android.md#开发和验证)，执行 `./scripts/build-android.ps1 -Official`。只使用 `artifacts/android/2.0.1/official/` 中验证过的 APK 和摘要。开发签名包不可用于正式发布。

### 汇总与签名

切回桌面 .NET 环境，设置 `ANDROID_HOME` 和 `JAVA_HOME`，运行[汇总脚本](../scripts/stage-release.ps1)。

```powershell
./scripts/stage-release.ps1
```

脚本按文件名复制四个发布文件和原有 `latest-exe.json`，逐项比对构建时的 SHA-256。复核正式 APK 的应用签名及 Windows 更新清单后，调用 `CIM.Release sign` 和 `verify` 分别生成、验证 DEB 和 APK 的签名清单。最后汇总七个文件的摘要，在 `artifacts/release/2.0.1/` 生成以下八项。若目标目录已存在，脚本会停止，需先将上一次结果单独保存。

```text
CIM-2.0.1-win-x64-Setup.exe
CIM-2.0.1-linux-x64.deb
CIM-2.0.1-linux-x64.tar.gz
CIM-2.0.1-android.apk
latest-exe.json
latest-deb.json
latest-apk.json
SHA256SUMS.txt
```

每份清单用 RSA-PSS/SHA-256 签署版本、精确文件名、字节数和 SHA-256。`latest-exe.json` 沿用旧格式，Windows 安装器本身没有 Authenticode 签名。`latest-deb.json` 只对应 x64 DEB，便携归档可以[手动核对摘要](network-and-data.md#核对下载文件)。`latest-apk.json` 用于下载校验，Android 还会检查应用签名和版本。

### 验证与发布

先在本地复核。`verify` 按安装包名选择同目录清单，最后一个参数模拟已安装版本。

```powershell
dotnet run --project tools/CIM.Release -c Release -- verify ./artifacts/release/2.0.1/CIM-2.0.1-win-x64-Setup.exe 2.0.0
dotnet run --project tools/CIM.Release -c Release -- verify ./artifacts/release/2.0.1/CIM-2.0.1-linux-x64.deb 2.0.0
dotnet run --project tools/CIM.Release -c Release -- verify ./artifacts/release/2.0.1/CIM-2.0.1-android.apk 2.0.0
```

构建脚本只生成本地文件。创建 GitHub Release 时使用和清单一致的标签 `v2.0.1`，上传上述八项，核对后设为[最新正式版](https://github.com/zengcheng-dev/CIM/releases/latest)。发布后分别检查三个平台的在线更新。

```powershell
dotnet run --project tools/CIM.Release -c Release -- check 2.0.0 windows
dotnet run --project tools/CIM.Release -c Release -- check 2.0.0 linux
dotnet run --project tools/CIM.Release -c Release -- check 2.0.0 android
```

`check` 省略平台时默认 Windows。检测到新版会下载、复核并清理临时包，不执行安装。再用 `2.0.1` 作为已安装版本运行，确认同版不提示更新。

[UpdateClient](../src/CIM.Infrastructure/Updates/UpdateClient.cs) 从最新正式版读取对应清单，核对签名和发布标签，按签名版本下载固定文件。旧 v2.0.0 缺少 DEB 和 APK 清单时，只有 HTTP 404 才会触发 Windows 清单兼容检查。远程版本不高于本机时可确认无需更新。若发现更高版本却缺少对应平台签名，客户端会拒绝安装。

实际客户端在启动时检查，也允许手动检查。用户确认后才下载，交给系统前再次核对独立目录中的文件。Windows 等待管理员授权，银河麒麟等 Linux x64 系统交给 DEB 安装器，缺少关联时保留文件路径供手动安装。Android 正式版通过 FileProvider 将已验证 APK 交给系统安装器。清理时只处理带有效启动记录、签名匹配、内容未变且目录内没有其他文件的缓存。
