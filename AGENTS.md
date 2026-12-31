# CIM 仓库协作指南

适用于整个仓库。使用中文交流和维护文档。开始前读 [README](README.md) 和相关模块，用 `git status --short --branch` 区分已有改动。保留用户的未提交工作，包括新项目、测试和资源。

## 找到改动位置

- [CIM.Core](src/CIM.Core) 负责聊天、协议、文件、只读共享与会议状态。平台能力通过接口注入，核心不依赖界面框架。
- [CIM.Infrastructure](src/CIM.Infrastructure) 负责 UDP 发现、双向 TLS、SQLite、资料迁移、更新和媒体适配。通过 `LanClient.Create` 组装节点。
- [CIM.Desktop](src/CIM.Desktop) 负责桌面、托盘、媒体和协助。[CIM.Mobile](src/CIM.Mobile) 负责手机和平板布局。[CIM.Android](src/CIM.Android) 负责生命周期、权限、文件选择和原生预览。
- [解决方案](CIM.sln) 包含移动界面和两个可执行测试项目。Android 入口独立构建。框架与版本看 [Directory.Build.props](Directory.Build.props)，依赖版本看 [Directory.Packages.props](Directory.Packages.props)。

## 保留产品行为

- 局域网直接通信，无中心服务器。改协议要验证新旧端互通，限制网络帧、队列和大文件读取的内存占用。区分普通在线公告和断线重连。
- 桌面手测使用独立的 `CIM_DATA_DIR`，每个实例一个目录。测试使用临时资料和合成媒体。不要把用户身份、聊天库、附件、私钥或签名材料写进仓库、示例或日志。
- Windows 升级保留资料、旧附件路径和自选目录。数据库变更兼容已有 `chat.db`，覆盖旧库、重复启动和异常恢复。事务提交后再更新界面快照。
- 备注按设备 ID 仅存本机，展示和搜索使用备注，发现、群成员名单、消息和提及保留原昵称。更改备注后要使历史搜索的空结果缓存失效。头像只传 128 × 128 的 JPEG 小图。验证新旧端互通、缓存命中、换图、清除及离线再连接。
- 聊天附件默认自动接收。共享目录只读，浏览时按需取数据。保留路径边界、共享撤销、文件完整性检查和可执行文件打开限制。远程协助保留双方同意、前台窗口限制和紧急停止。
- 界面沿用浅色、蓝色和圆角。桌面保留右键菜单，移动端兼顾触控、软键盘、系统返回和旋转。不要阻塞 UI，切换会话、关窗或结束共享时取消过期工作。

## 验证和交付

在仓库根目录运行。测试项目是控制台程序，需要实际执行。

```powershell
python scripts/verify.py --docs-only
python scripts/verify.py
```

第一条只检查文档。第二条还会构建 Release，顺序运行[核心与桌面测试](tests/CIM.Tests)和[移动端联测](tests/CIM.Mobile.Tests)。

- 媒体、投屏和协助变更按[专项测试说明](docs/development.md#运行回归测试)验证。报告中区分模拟测试、原生窗口与真机结果。
- 移动端变更按 [Android 指南](docs/android.md) 构建 APK，检查手机竖屏、平板横屏、中文、软键盘和重启。分享变更覆盖系统分享冷启动与热启动、相册多选、拍照、收件人确认与取消。只用隔离测试设备和合成数据。共享下载和聊天附件的存储位置不同。验证 Android 下载时覆盖系统通知允许和拒绝、重名文件、失败清理及点击打开，检查好友与局域网成员去重和分组。同渠道更新使用同签名覆盖安装。正式 APK 使用独立包名与签名，禁止上传本地测试 APK。
- 查找记录只读当前会话，按本机日期筛选。测试关键词和日期组合、跨页定位、清空、来信时的位置与草稿，避免在界面线程扫描历史记录。修改分页或查找时运行 `dotnet run --project tests/CIM.Tests -c Release -- --history-scale` 做 12 万条消息专项回归。
- Linux 同时提供 x64 便携版和 [Debian 安装包](scripts/build-deb.py)，两者使用同一份自包含目录。检查菜单、图标、启动权限和校验清单。主窗口仅用系统标题栏，回归时区分无头测试和实际桌面验证。
- Windows 使用 [NSIS](packaging/windows/CIM.nsi) 多文件安装器。打包时核对运行时、卸载入口和更新清单。产物留在 `artifacts/`。跨平台发布使用[汇总脚本](scripts/stage-release.ps1)验证正式 APK 和 Windows 清单，合并校验值。构建与公开发布分开处理，按用户当前指示决定发布范围。

## 改代码时同步维护文档

| 变化 | 同步检查 |
| --- | --- |
| 功能入口、行为或平台差异 | [首页](README.md)、[使用指南](docs/guide.md)、[移动端](docs/android.md) |
| 数据位置、共享边界、协议与权限 | [网络与隐私](docs/network-and-data.md) 和迁移测试 |
| 项目结构、依赖、命令、打包或测试 | [开发与打包](docs/development.md)、[验证脚本](scripts/verify.py) 和本文件 |
| 标识、布局或操作截图 | [品牌说明](docs/brand.md) 及使用测试数据生成的示例图 |

同一次任务中修正过时的说明和示例，核对本地链接。保留版本历史的原版本号。临时进度、机器路径和本次性能数据放在本地报告中。
