# 开发与打包

[返回首页](../README.md) · [使用指南](guide.md) · [网络与隐私](network-and-data.md)

开发前先看[仓库协作指南](../AGENTS.md)。修改代码时一并更新涉及的使用说明、资料路径、构建或验证步骤。

## 从源码运行

项目目标为 `net11.0`，使用 [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) 构建。首次还原依赖需要访问 NuGet。Linux 需要图形桌面、X11 或 XWayland 和中文字体。以下命令均在仓库根目录运行。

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
| [src/CIM.Mobile](../src/CIM.Mobile) | 手机与平板的自适应界面，复用桌面图标和聊天核心 |
| [src/CIM.Android](../src/CIM.Android) | [Android 入口和本地打包](android.md)，管理权限、网络变化、存储、预览和系统提示音 |
| [tests/CIM.Mobile.Tests](../tests/CIM.Mobile.Tests) | 移动布局与交互回归，使用独立资料和两个真实聊天节点 |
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

启动时，SQLite 使用只包含发送中消息的部分索引恢复中断的发送。旧库首次打开会建立索引，以后无需扫描整张历史表。重复使用相同昵称不会改写资料。存储测试会在临时旧库中检查升级、幂等性、恢复状态和查询计划。

### 聊天记录和定位

[历史查询](../src/CIM.Infrastructure/Storage/ChatStore.History.cs)使用独立的 SQLite 只读连接，按会话、消息序号和发送人定位。日历按本地自然日取区间，按月检查日期索引。关键词按字面匹配正文、文件名或发送人，每次最多两个后台查询。输入变化或关窗会取消旧请求。实时消息缓存最多保留六个会话，合计不超过 500 条，向前翻历史不挤占实时缓存。

[桌面端定位](../src/CIM.Desktop/Views/HistoryNavigation.cs)加载目标前后各 25 条消息，再按需要向两端翻页，聊天区最多保留 200 行。搜索结果每页 24 条。[移动端查找](../src/CIM.Mobile/MobileHistory.cs)单独保留结果页和上下文。[移动端会话](../src/CIM.Mobile/ChatView.cs)每页 32 条，最多同时保留 128 个气泡。更改历史读取时应回归日期边界、同名消息、连续翻页、清空和来信时的阅读位置。

### 好友协助协议

双方在私聊会议握手时协商 `AttendedControl`。仅在双方互为好友且 Windows 共享方已产生画面时，才会通知观看方可以申请。Windows、macOS 和 Linux 均可发起申请。群会议和未协商此能力的旧客户端仍可正常观看。

[MeetingControl.cs](../src/CIM.Core/Meetings/MeetingControl.cs) 将授权绑定到当前会议、双向 TLS 连接、对方设备和本次共享。控制消息不经过会议转发。共享方为每次确认生成本地标识，批准时再生成独立的授权标识。接收端检查授权、序号、时间戳和[输入白名单](../src/CIM.Core/Meetings/RemoteInput.cs)，拒绝重复或过期的输入。

申请 30 秒后过期，30 秒内最多弹出 3 次申请。授权最多持续 10 分钟。连续 60 秒无控制输入、画面中断 4 秒或控制心跳中断 4 秒，都会使授权失效。

[SharingToolbar.cs](../src/CIM.Desktop/Views/SharingToolbar.cs) 在共享方本机确认当前应用窗口，注册紧急停止键并持续显示停止入口。[WindowsAssistance.cs](../src/CIM.Desktop/Views/WindowsAssistance.cs) 只处理获准窗口的常用按键和鼠标事件，窗口或前台状态变化会撤销控制。操作流程见[好友远程协助](guide.md#好友远程协助)。

### 媒体预览

Windows x64 的[视频封面和播放器](../src/CIM.Desktop/Views/VideoPlayer.cs) 通过 LibVLCSharp 3.10.2 动态加载 VideoLAN.LibVLC.Windows 3.0.24。[LocalVideo.cs](../src/CIM.Desktop/Views/LocalVideo.cs) 检查本机路径和媒体结构。[VideoStreamInput.cs](../src/CIM.Desktop/Views/VideoStreamInput.cs) 负责读取和定位本机文件流或 CIM 共享流。支持 MP4、M4V、MOV、MKV、WebM 和 AVI。封面解码关闭声音。图片及 GIF 使用 SkiaSharp，Windows 音频消息沿用系统媒体组件。

[VideoRuntime.targets](../src/CIM.Desktop/VideoRuntime.targets) 列出随包分发的 x64 动态库和插件，限定本地流输入，排除网络地址处理、播放列表和脚本组件。打包时保留 `libvlc/win-x64/` 的目录结构，以及 `libvlc/` 下的 [VideoLAN.txt](../packaging/windows/VideoLAN.txt) 和 [LGPL-2.1.txt](../packaging/windows/LGPL-2.1.txt)。组件来源和对应源码地址见 VideoLAN.txt。

### 局域网文件夹

`src/CIM.Core/Sharing` 负责只读目录、分页、路径与文件句柄核对、按需范围读取。目录列表与视频预览独立于聊天附件的自动接收流程。共享视频使用同一条 TLS 连接，在用户跳转时请求新的范围。停止共享会撤销本次访问权限。只有明确下载文件时才批量发出连续范围请求，最多预先请求四个 256 KiB 的范围。预览与拖动进度条沿用按需读取。

## 运行回归测试

在仓库根目录执行下列命令。验证脚本使用 Python 3.9 及以上版本的标准库。

```sh
python scripts/verify.py --docs-only
python scripts/verify.py
```

第一条检查本地链接、图片、标题、项目清单、目标框架和当前安装包文件名中的版本号，包含使用指南和校验命令。检查不联网也不修改文件。第二条额外运行 Release 构建和两套控制台测试。Android APK 需要单独[构建和验证](android.md#开发和验证)。

只检查某个模块时，可以按需选择下面的命令。

```sh
dotnet run --project tests/CIM.Tests -c Release -- --storage
dotnet run --project tests/CIM.Tests -c Release -- --history-scale
dotnet run --project tests/CIM.Tests -c Release
dotnet run --project tests/CIM.Mobile.Tests -c Release
```

[长会话专项](../tests/CIM.Tests/HistoryScaleTests.cs)通过 `--history-scale` 单独执行。它在临时库生成 12 万条消息，用无头窗口检查首屏、连续 8 页的行数与顺序、定位第 1723 条和返回最新。按显示条数和内容判断通过，避免机器负载造成计时误判。

测试入口在 [Program.cs](../tests/CIM.Tests/Program.cs)，断言失败会使进程以非零状态退出。测试使用临时资料目录和端口。运行环境需要允许本机套接字通信及 UDP 广播、组播。

- 存储与聊天覆盖 SQLite 快照、并发写入、设备发现、双向 TLS、多节点收发、好友与群成员校验、自动接收、取消与重试、重启恢复。
- 运行[个人资料测试](../tests/CIM.Tests/ProfileTests.cs)和[头像互通测试](../tests/CIM.Tests/AvatarSyncTests.cs)，检查旧资料升级、同名联系人、改名、备注查找与清空，以及新旧客户端发现、图片同步和移除。桌面与移动共用[头像处理](../src/CIM.Desktop/Views/AvatarImages.cs)，在后台解码、按方向居中裁剪并重新编码。
- 手机共享下载用 [Android 下载适配器](../src/CIM.Android/AndroidDownloads.cs) 保存到系统 Download，测试通知允许和拒绝、保存失败、点击对应文件及未安装阅读器。分组列表用[独立联系人测试](../tests/CIM.Mobile.Tests/ContactGroupsTests.cs)覆盖长列表和手机、平板布局。
- Windows 前置提醒需要真实窗口验证。用临时资料启动 CIM，另开普通程序遮住它，分别测试被覆盖、隐藏、最小化和隐藏且最小化。收到私聊或提及时应恢复并显示目标会话，随后其他应用仍可覆盖它。普通群消息不应唤起聊天窗。系统决定是否转移键盘焦点。
- [桌面消息测试](../tests/CIM.Tests/MessageTextTests.cs)和[手机消息测试](../tests/CIM.Mobile.Tests/MessageLinkTests.cs)覆盖混合文字与链接、原文复制及手势，使用模拟浏览器验证点击目标。
- [输入框高度测试](../tests/CIM.Tests/ComposerResizeTests.cs)覆盖桌面与 Linux 布局的上下拖动、边距、草稿、窗口缩小及双击还原。
- [长列表与滚动测试](../tests/CIM.Tests/SidebarScaleTests.cs)和[连续检索测试](../tests/CIM.Tests/SearchScaleTests.cs)随 `--history-scale` 运行。检索优化只复用完整结果的行号，收到新消息时补查新行，清空历史和更改备注时使缓存失效。跨页、取消和新消息到达都需要回归。
- [传输测试](../tests/CIM.Tests/TransferPerformanceTests.cs)验证并发、缓冲边界和错误处理。比较性能时分开记录本地复制、共享保存与实际网络传输。
- [Linux 窗口测试](../tests/CIM.Tests/LinuxWindowTests.cs) 用无头窗口检查自绘登录页、聊天和共享页，覆盖八个方向的缩放区域、最大化与圆角恢复、最小化和关闭。Linux 的 X11 后端显式设置 `SystemDecorations.None`。另在目标桌面确认没有第二排窗口按钮，检查拖动、边缘缩放、双击和桌面合成效果。
- [移动联测](../tests/CIM.Mobile.Tests/Program.cs) 覆盖选择收件人、发送确认、多人群聊和临时文件清理。Android 设备另测冷启动与热启动接收 `ACTION_SEND` 和 `ACTION_SEND_MULTIPLE`、系统相册、拍照、返回取消和同签名升级。
- [附件交互测试](../tests/CIM.Tests/AttachmentMenuTests.cs) 验证左右键操作、图片名称隐藏和传入默认应用的文档路径。[提示音测试](../tests/CIM.Tests/SoundTests.cs) 验证默认设置、静音、连续收信和重启。两项测试使用替身，不打开外部应用或播放系统声音。
- [ProfileMigrationTests.cs](../tests/CIM.Tests/ProfileMigrationTests.cs) 在临时目录验证资料锁、Windows 迁移、旧路径和自选目录保留、身份核对、重复升级以及缺少权限或资料损坏时的行为。
- [邀请弹窗测试](../tests/CIM.Tests/MeetingInvitationTests.cs)覆盖私聊与群聊范围、后台提示、主动加入、暂不加入、过期和重复通知。参会与申请控制分开验证。
- Windows x64 随包附带 libjpeg-turbo 3.2.2。使用 [TurboJPEG 接口](https://github.com/libjpeg-turbo/libjpeg-turbo/blob/3.2.2/src/turbojpeg.h)压缩捕获缓冲区，接收端解码到独立可写位图。更新依赖时同步核对上游 vc-x64 发行物、[安装包校验](../scripts/test-setup.ps1)与随包许可。[动态画面测试](../tests/CIM.Tests/ScreenCodecTests.cs)验证像素、尺寸、损坏帧及耗时。
- 运行 `dotnet run --project tests/CIM.Tests -c Release -- --screen` 可单独验证屏幕传输。[通道协商](../src/CIM.Core/Meetings/ScreenChannel.cs)使用双向 TLS 内交换的随机数，分别派生收发方向的分片密钥和探测用密钥。每个方向使用严格递增的帧号，切换共享者不会重置计数。
- [画面分片](../src/CIM.Core/Meetings/ScreenDatagrams.cs)限制每包最多 1350 字节，最多同时重组三帧，按组进行单片丢失恢复。[会议连接](../src/CIM.Core/Meetings/MeetingWire.cs)通过 TLS 确定画面所属的共享者和顺序，最多等 32 毫秒补齐当前画面，缺帧也发回执。缺失持续时[临时切回可靠通道](../src/CIM.Core/Meetings/ScreenPath.cs)，五秒后重试。参见[阻断与恢复测试](../tests/CIM.Tests/ScreenFailoverTests.cs)。
- [自适应控制](../src/CIM.Core/Meetings/ScreenFlow.cs)根据积压时长和独立的丢帧时段调整档位。短时卡顿不重复计数，持续阻塞时减少同时在途的画面。采集负载使用平滑值判断能否恢复。
- 会议测试用三台模拟设备传输合成 JPEG，并在演示者上行和主持人向观看者转发的链路上分别注入延迟，检查白板同步、降档和恢复。传输测试使用预编码画面，实际录屏性能还受硬件和桌面内容影响。
- [MeetingControlTests.cs](../tests/CIM.Tests/MeetingControlTests.cs) 用内存连接和模拟时钟检查授权、撤销、断线、超时与旧事件隔离。[AssistanceTests.cs](../tests/CIM.Tests/AssistanceTests.cs) 用模拟窗口验证坐标、按键和前台窗口限制。测试不会向真实应用发送输入。
- 媒体测试检查图片与动图解码、视频容器及 MP3、WAV、M4A 文件结构。测试使用合成数据，不录屏、不开启麦克风。更新测试验证清单、版本和安装包。桌面测试用 Avalonia 无头环境驱动界面。

只跑桌面测试并生成预览图时，可在 PowerShell 中指定输出目录。预览使用测试数据。

```powershell
$env:CIM_PREVIEW_DIR = Join-Path (Get-Location).Path 'artifacts/preview'
dotnet run --project tests/CIM.Tests -c Release -- --desktop
```

在 Windows 上将环境变量 `CIM_TEST_VIDEO` 设为数秒长的合成静音 MP4 路径，可联测从聊天封面打开、暂停、跳转与重播。运行 `dotnet run --project tests/CIM.Tests -c Release -- --native-video <测试视频路径>` 可在 Win32 窗口下反复打开并检查文件释放。发布脚本检测到该变量也会运行此项。另可设置 `CIM_TEST_SHARED_VIDEO` 指向大于 32 MiB 的合成静音长视频，核对跨端按需播放、跳转与撤销。

## 构建可分发程序

发布脚本使用 Python 3 标准库和 `dotnet publish`。程序以多文件、自包含方式发布，保留启动器、.NET 运行时、原生库和应用依赖。用户运行 CIM 不需要 Python 或单独安装 .NET。

### Linux 安装包和便携版

```sh
python scripts/publish.py linux-x64
python scripts/build-deb.py --output-dir artifacts/local
python scripts/build-deb.py --verify artifacts/local/CIM-2.0.0-linux-x64.deb
```

第一条准备 `artifacts/linux-x64/` 和便携归档。后两条使用同一目录[生成和验证 Debian 包](../scripts/build-deb.py)，检查架构、依赖清单、权限、图标和文件内容。安装目标为 `/usr/lib/cim/`，命令入口为 `/usr/bin/cim`。桌面菜单读取 `/usr/share/applications/cim.desktop`。验证机上还可执行 `dpkg-deb --info` 和 `dpkg-deb --contents` 加包路径，安装与卸载流程见 [Linux 使用指南](guide.md#linux-x64)。

v2.0.0 仅发布 Windows、Linux 和 Android 安装文件。下表也列出使用 `publish.py` 单独指定其他桌面目标时的归档名称。

| 目标 | v2.0.0 输出文件 | 入口 |
| --- | --- | --- |
| `linux-x64` 安装包 | `CIM-2.0.0-linux-x64.deb` | apt 安装后运行 `cim` |
| `linux-x64` | `CIM-2.0.0-linux-x64.tar.gz` | 解压到空目录后运行 `./CIM.Desktop` |
| `osx-x64` | `CIM-2.0.0-osx-x64.zip` | Intel 版 `CIM.app` |
| `osx-arm64` | `CIM-2.0.0-osx-arm64.zip` | Apple 芯片版 `CIM.app` |

脚本会核对目标平台、版本和运行时依赖，并为归档内的启动器保留可执行权限。请在目标平台验证启动和局域网通信。自行构建的 macOS 包未经 Apple 公证。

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

1. 在 `Directory.Build.props` 调高版本号，更新首页与使用文档中的当前产物名。构建 Android 新版本时一并递增 `CIM.Android.csproj` 中的 `ApplicationVersion`，保留包名与签名。以下示例使用 `2.0.0`。
2. 从仓库根目录运行发布脚本。仅生成 Windows 版时省略 `-IncludeLinux`。有 7-Zip 时，可加 `-SevenZip 'C:\Program Files\7-Zip\7z.exe'`，对照发布目录逐文件校验安装包、运行时依赖和权限声明。该验证不会启动安装向导。

   ```powershell
   ./scripts/release-windows.ps1 -IncludeLinux
   ```

3. 脚本会编译、执行桌面与移动回归、构建 Windows 安装程序、签署并验证更新清单，按需生成 Linux 压缩包和 `.deb` 安装包。所有产物完成校验后才从本地暂存目录逐个替换同名文件，压缩期间原安装包仍可用。检查 `artifacts/windows/2.0.0/` 中的五个发布文件。

   ```text
   CIM-2.0.0-win-x64-Setup.exe
   CIM-2.0.0-linux-x64.tar.gz
   CIM-2.0.0-linux-x64.deb
   latest-exe.json
   SHA256SUMS.txt
   ```

4. 在 Android 构建环境下，按 [Android 签名说明](android.md#开发和验证)执行 `./scripts/build-android.ps1 -Official`。切回能运行桌面版 .NET 的环境，设置 `ANDROID_HOME` 和 `JAVA_HOME`，执行 [汇总脚本](../scripts/stage-release.ps1) `./scripts/stage-release.ps1`。该脚本再次验证正式 APK 签名及 Windows 清单，在 `artifacts/release/2.0.0/` 生成四个安装文件、签名更新清单和统一的 `SHA256SUMS.txt`。
5. 构建脚本只准备本地文件。创建 GitHub Release 时使用与清单一致的标签，例如 `v2.0.0`。将选定平台的文件与相应清单作为附件上传，核对完毕后发布为最新正式版。客户端从 [最新正式发布](https://github.com/zengcheng-dev/CIM/releases/latest) 获取 `latest-exe.json`，并从签名版本对应的标签下载 Windows 安装程序。
6. 用下方命令先验证本地清单和安装程序，再检查已发布的最新正式版。最后一个参数模拟较早的已安装版本。在线检查在有新版时会下载安装包、验证并丢弃临时文件，不执行安装程序。

   ```powershell
   dotnet run --project tools/CIM.Release -c Release -- verify ./artifacts/windows/2.0.0/CIM-2.0.0-win-x64-Setup.exe 1.1.6
   dotnet run --project tools/CIM.Release -c Release -- check 1.1.6
   ```

`latest-exe.json` 的签名涵盖版本、Windows 安装包名称、文件长度和 SHA-256。安装程序本身没有 Windows Authenticode 签名。其他平台使用手动更新，下载文件可按[校验说明](network-and-data.md#核对下载文件)核对。
