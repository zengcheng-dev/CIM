<p align="center">
  <img src="src/CIM.Desktop/Images/CIM.png" width="88" height="88" alt="CIM">
</p>

<h1 align="center">CIM · 局域网聊天</h1>

<p align="center">
  同一个局域网，取个昵称就能聊天、传文件、开会。<br>
  无需注册或搭建服务器，没有互联网也能用。
</p>

<p align="center">
  <a href="https://github.com/ProCheng/CIM/releases/latest"><strong>下载最新版</strong></a>　·
  <a href="docs/guide.md">使用指南</a>　·
  <a href="docs/network-and-data.md">网络与隐私</a>　·
  <a href="docs/development.md">开发与打包</a>
</p>

## 下载 v1.1.6

每台电脑各装一份，安装包和压缩包均包含 .NET 运行时。

| 系统 | 下载 | 启动方式 |
| --- | --- | --- |
| Windows x64 | [CIM-1.1.6-win-x64-Setup.exe](https://github.com/ProCheng/CIM/releases/download/v1.1.6/CIM-1.1.6-win-x64-Setup.exe) | 双击安装，需要管理员授权 |
| macOS · Apple 芯片 | [CIM-1.1.6-osx-arm64.zip](https://github.com/ProCheng/CIM/releases/download/v1.1.6/CIM-1.1.6-osx-arm64.zip) | 解压后打开 `CIM.app` |
| macOS · Intel 芯片 | [CIM-1.1.6-osx-x64.zip](https://github.com/ProCheng/CIM/releases/download/v1.1.6/CIM-1.1.6-osx-x64.zip) | 解压后打开 `CIM.app` |
| Linux x64 | [CIM-1.1.6-linux-x64.tar.gz](https://github.com/ProCheng/CIM/releases/download/v1.1.6/CIM-1.1.6-linux-x64.tar.gz) | 解压到空目录，运行 `./CIM.Desktop` |

[SHA-256 校验值](https://github.com/ProCheng/CIM/releases/download/v1.1.6/SHA256SUMS.txt) · [Windows 签名更新清单](https://github.com/ProCheng/CIM/releases/download/v1.1.6/latest-exe.json) · [本版发布说明](https://github.com/ProCheng/CIM/releases/tag/v1.1.6)

**Windows v1.1.5 用户**可直接点「检查更新」，或等下次启动时收到提示。确认后，CIM 会从 GitHub 下载并校验安装包，再打开安装向导。**使用 v1.1.4 或更早版本**的用户需要[手动安装一次新版](docs/guide.md#更新与卸载)。访问不了 GitHub 时，局域网功能照常使用。

## 从大厅聊起

把电脑连到同一个允许设备互访的 IPv4 子网。打开 CIM，输入昵称，点「进入大厅」。在「附近」选中同伴即可私聊，点搜索框旁的「＋」可以建群。

![CIM 局域网大厅，左侧是会话和附近的人，右侧是项目讨论和文件卡片](docs/chat.png)

- **找人和发消息**　可以加好友，也可以直接私聊。在群里或大厅输入 `@` 选择成员，或者用 `@全员` 提醒大家。
- **传文件**　把一个或多个文件拖进聊天区，核对接收方后点「发送」。单个文件最大 16 GiB。双方请保持在线，直到接收方看到「已保存」。
- **查看记录**　好友、群名单、聊天记录和文件保存在本机。消息只发给当时在线的设备，离线期间的内容不会补发。

## 在聊天里查看文件

新附件会自动下载。图片和 GIF 动图可以直接看，点缩略图可放大。Windows 版还可以点视频封面观看，或用消息里的播放条听音频。音视频只在你点击后播放。

<details>
<summary>查看聊天预览和拖放发送界面</summary>

![图片在消息中按原始比例显示](docs/media.png)

![拖入多个文件后确认接收人和文件清单](docs/send-files.png)

</details>

右键已保存的附件，可以复制文件、复制文件路径、打开所在文件夹或另存为。点左上角头像，在「个人设置」里更改文件保存位置。旧文件保留在原处。下载因掉线中断时，对方重新上线后最多自动重试两次，每次从头下载。详见[收发文件](docs/guide.md#收发文件)。

## 把讨论搬到白板上

从私聊或群聊发起会议，最多 16 人。大家可以在同一块白板上画图、标注，也可以观看共享画面。主持人的电脑负责转发和同步，会议期间需要保持在线。

![两位成员在 CIM 协作白板上讨论桌面与移动端的布局](docs/meeting.png)

Windows 版支持会议语音和主动共享主屏幕，最高 1080p，目标 30 帧/秒。网络拥堵时自动降档，稳定后逐步恢复。macOS 和 Linux 版可参加白板会议和观看共享画面。

## 使用前须知

- 建议只在可信的局域网使用。附近设备能看到昵称和设备 ID。连接使用双向 TLS，保存在电脑上的聊天记录和文件未加密。
- 如果大厅里只有自己，先确认另一台电脑已进入大厅，再检查访客 Wi-Fi、设备隔离和防火墙。详见[网络排查与本机资料](docs/network-and-data.md)。
- macOS 和 Linux 版需手动更新。各平台安装说明、消息提醒、文件管理和 Windows 好友远程协助见[使用指南](docs/guide.md)。

---

CIM 使用 .NET 10 和 Avalonia 开发，采用 [MIT 许可证](LICENSE)。源码构建、回归测试和发布流程见[开发与打包](docs/development.md)。
