# 开发与打包

[返回首页](../README.md) · [使用指南](guide.md) · [网络与隐私](network-and-data.md)

## 从源码运行

需要能编译 `net10.0` 的 .NET SDK，建议使用 .NET 10 SDK。首次还原依赖需要访问 NuGet。Linux 需要图形桌面、X11 或 XWayland 和中文字体。以下命令均在仓库根目录运行。

```sh
dotnet build CIM.sln -c Release
dotnet run --project src/CIM.Desktop -c Release --no-build
```

开发版默认使用当前用户的资料目录。若要隔离日常聊天记录，请先设置 `CIM_DATA_DIR`。每个新目录会生成独立的设备身份。一个资料目录同一时间只能有一个运行中的实例。

在一台 Windows 电脑上模拟两台设备时，分别打开两个 PowerShell 窗口，在第一个窗口运行下方命令，在第二个窗口把 `CIM-dev-a` 改成 `CIM-dev-b`。这两个实例会使用真实的局域网发现协议。

```powershell
$env:CIM_DATA_DIR = Join-Path $env:TEMP 'CIM-dev-a'
dotnet run --project src/CIM.Desktop -c Release --no-build
```

常规开发环境和显式设置 `CIM_DATA_DIR` 的实例不会写入 Windows 登录启动项，默认将收发文件放在资料目录的 `Files/`。Windows 和 Linux 自包含版在未指定 `CIM_DATA_DIR` 时优先使用程序目录下的 `Files/<设备 ID 前 12 位>`，不可写时回退到资料目录。macOS 默认使用资料目录。详见[收发文件保存在哪里](network-and-data.md#收发文件保存在哪里)。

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

[ArchiveLocations.cs](../src/CIM.Core/Chat/ArchiveLocations.cs) 管理收发目录，在资料目录的 `file-locations.json` 中记录用户选择及历史目录。切换位置只影响新文件。[AutoReceive.cs](../src/CIM.Core/Chat/AutoReceive.cs) 根据持久化的待接收记录恢复任务。掉线或异常退出后，对方上线时最多自动重试两次，每次从头下载。取消任务会清除该记录。

三段版本号和公共编译设置见 [Directory.Build.props](../Directory.Build.props)，依赖包版本见 [Directory.Packages.props](../Directory.Packages.props)。产品图标见[图标源文件与生成说明](brand.md)。

## 运行回归测试

```sh
dotnet run --project tests/CIM.Tests -c Release
```

测试入口在 [Program.cs](../tests/CIM.Tests/Program.cs)，断言失败会使进程以非零状态退出。测试使用临时资料目录和端口。运行环境需要允许本机套接字通信及 UDP 广播、组播。

- 存储与聊天覆盖 SQLite 快照、并发写入、设备发现、双向 TLS、多节点收发、好友与群成员校验、自动接收、取消与重试、重启恢复。
- 会议测试用三台模拟设备传输合成 JPEG，并在演示者上行和主持人向观看者转发的链路上分别注入延迟，检查白板同步、降档和恢复。传输测试使用预编码画面，实际录屏性能还受硬件和桌面内容影响。
- 媒体测试使用合成数据，检查图片与动图解码、视频容器及 MP3、WAV、M4A 文件结构，不录屏、不打开麦克风、不启动远程协助。Windows 音视频的实际播放能力还取决于系统解码器。更新测试验证清单、版本和安装包。桌面测试用 Avalonia 无头环境驱动界面。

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

| 目标 | v1.1.6 输出文件 | 入口 |
| --- | --- | --- |
| `linux-x64` | `CIM-1.1.6-linux-x64.tar.gz` | 解压到空目录后运行 `./CIM.Desktop` |
| `osx-x64` | `CIM-1.1.6-osx-x64.zip` | Intel 版 `CIM.app` |
| `osx-arm64` | `CIM-1.1.6-osx-arm64.zip` | Apple 芯片版 `CIM.app` |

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

1. 在 `Directory.Build.props` 调高版本号，同步 README 中的固定版本和下载链接。以下示例使用 `1.1.6`。
2. 从仓库根目录运行发布脚本。仅生成 Windows 版时省略 `-AllPlatforms`。有 7-Zip 时，可加 `-SevenZip 'C:\Program Files\7-Zip\7z.exe'`，对照发布目录逐文件校验安装包、运行时依赖和权限声明。该验证不会启动安装向导。

   ```powershell
   ./scripts/release-windows.ps1 -AllPlatforms
   ```

3. 脚本会编译、执行回归测试、构建 Windows 安装程序、签署并验证更新清单，按需生成其他平台归档，最后写出校验值。检查 `artifacts/windows/1.1.6/` 中的六个发布文件。

   ```text
   CIM-1.1.6-win-x64-Setup.exe
   CIM-1.1.6-linux-x64.tar.gz
   CIM-1.1.6-osx-arm64.zip
   CIM-1.1.6-osx-x64.zip
   latest-exe.json
   SHA256SUMS.txt
   ```

4. 构建脚本只准备本地文件。创建 GitHub Release 时使用与清单一致的标签，例如 `v1.1.6`。将六个文件作为附件上传，核对完毕后发布为最新正式版。客户端从 [最新正式发布](https://github.com/ProCheng/CIM/releases/latest) 获取 `latest-exe.json`，并从签名版本对应的标签下载 Windows 安装程序。
5. 用下方命令先验证本地清单和安装程序，再检查已发布的最新正式版。最后一个参数模拟较早的已安装版本。在线检查在有新版时会下载安装包、验证并丢弃临时文件，不执行安装程序。

   ```powershell
   dotnet run --project tools/CIM.Release -c Release -- verify ./artifacts/windows/1.1.6/CIM-1.1.6-win-x64-Setup.exe 1.1.5
   dotnet run --project tools/CIM.Release -c Release -- check 1.1.5
   ```

`latest-exe.json` 的签名涵盖版本、Windows 安装包名称、文件长度和 SHA-256。安装程序本身没有 Windows Authenticode 签名。其他平台使用手动更新，下载文件可按[校验说明](network-and-data.md#核对下载文件)核对。
