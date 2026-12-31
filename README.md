<p align="center">
  <img src="src/CIM.Desktop/Images/CIM.png" width="88" height="88" alt="CIM">
</p>

<h1 align="center">CIM · 局域网聊天</h1>

<p align="center">
  同一个局域网，取个昵称就能聊天、传文件、开会。<br>
  无需注册或搭建服务器，没有互联网也能用。
</p>

<p align="center">
  <a href="https://github.com/zengcheng-dev/CIM/releases/latest"><strong>下载最新版</strong></a>　·
  <a href="docs/guide.md">使用指南</a>　·
  <a href="docs/network-and-data.md">网络与隐私</a>　·
  <a href="docs/development.md">开发与打包</a>　·
  <a href="AGENTS.md">仓库协作指南</a>
</p>

## 选择设备

**[v1.2.0](https://github.com/zengcheng-dev/CIM/releases/tag/v1.2.0)** 支持在电脑、手机和平板之间聊天和传文件。安装包已包含 .NET 运行时，可下载后带到离线局域网安装。

| 系统 | 直接下载 | 启动方式 |
| --- | --- | --- |
| Windows x64 | [CIM-1.2.0-win-x64-Setup.exe](https://github.com/zengcheng-dev/CIM/releases/download/v1.2.0/CIM-1.2.0-win-x64-Setup.exe) | 双击安装，需要管理员授权 |
| Debian / Ubuntu x64 | [CIM-1.2.0-linux-x64.deb](https://github.com/zengcheng-dev/CIM/releases/download/v1.2.0/CIM-1.2.0-linux-x64.deb) | [用 apt 安装](docs/guide.md#linux-x64)，在应用菜单打开 CIM |
| Linux x64 便携版 | [CIM-1.2.0-linux-x64.tar.gz](https://github.com/zengcheng-dev/CIM/releases/download/v1.2.0/CIM-1.2.0-linux-x64.tar.gz) | 解压到空目录，运行 `./CIM.Desktop` |
| Android 手机与平板 · ARM64、x86_64 | [CIM-1.2.0-android.apk](https://github.com/zengcheng-dev/CIM/releases/download/v1.2.0/CIM-1.2.0-android.apk) | [Android 8.0 及以上](docs/android.md) |

**旧版 Windows 用户请手动升级一次。** 仓库更名后，v1.1.5 至 v1.1.7 的更新器会拒绝旧地址的跳转。退出托盘里的 CIM，运行上方安装包覆盖安装，无需卸载。v1.1.8 起，启动或点击「检查更新」会从新地址读取签名清单，经你确认后下载并校验安装包。Linux 与 Android 请手动更新。[核对下载文件](docs/network-and-data.md#核对下载文件)

> **首次升级请留出资料副本所需的空间。** Windows 版会把聊天数据库、设备身份和旧资料目录内的附件复制到 `安装目录\Data\<当前账户 SID>\`。原件保留，原安装目录 `Files` 下的附件及外部自选目录继续可用。升级和卸载均保留本机资料。请定期[备份聊天记录和附件](docs/network-and-data.md#备份与清理)。

## v1.2.0 · 常用会话放在前面

**电脑右键会话，手机长按会话。** 把常联系的人和群置顶，也可以只给忙碌的群打开免打扰。未读数会保留，私聊和 @ 提醒也会静音。两个开关各自独立，只对当前设备生效。

<p align="center">
  <img src="docs/pinned-chats.png" width="70%" alt="电脑会话列表里置顶的项目群和联系人">
  <img src="docs/mobile-pinned.png" width="22%" alt="手机上置顶的私聊和群聊">
</p>

- **会话列表**　桌面端按可视区域创建列表行，手机端减少无变化时的重绘。
- **查找记录**　逐步补全关键词时，如果上一次结果已经找全，只在这些记录和新消息中继续查找。
- **文件传输**　读写文件时同步处理校验，减少大文件传输中的等待和重复计算。
- **Linux 桌面**　主窗口改用与 Windows 一致的圆角和窗口按钮，支持拖动边缘调整大小。

## 从大厅聊起

把电脑连到同一个允许设备互访的 IPv4 子网。打开 CIM，输入昵称，点「进入大厅」。在「好友 → 局域网成员」中选中同伴即可私聊，点搜索框旁的「＋」可以建群。

![CIM 局域网大厅，左侧是会话和局域网成员，右侧是项目讨论和文件卡片](docs/chat.png)

- **找人和发消息**　可以加好友，也可以直接私聊。在群里或大厅输入 `@` 选择成员，或者用 `@全员` 提醒大家。
- **备注与头像**　在私聊里[给对方设置备注](docs/guide.md#备注与头像)，能按备注找人和查聊天记录。备注只留在本机。自己的头像可在设置中更换，局域网里的新版 CIM 可以看到。
- **消息提醒**　新消息提示音默认开启，连续消息合并提醒。点左上角头像进入「个人设置 → 常规」即可关闭声音。未设免打扰的会话收到私聊、@你或 @全员时，桌面端会把对应会话带到前面。普通群消息仅提醒。
- **传文件**　把一个或多个文件拖进聊天区，核对接收方后点「发送」。单个文件最大 16 GiB。双方请保持在线，直到接收方看到「已保存」。
- **查找聊天内容**　在会话中点右上角的放大镜，或按 `Ctrl + Shift + F`。按日期、文件类型或关键词筛选，点击结果就能[回到那条消息](docs/guide.md#查找聊天内容)。
- **查看记录**　好友、群名单、聊天记录和文件保存在本机。消息只发给当时在线的设备，离线期间的内容不会补发。

## 从手机分享给同事

手机「好友」页把好友和其他局域网成员分开显示。在「共享」点文件即可保存到系统下载目录。完成后点「打开」或系统通知，交给默认应用查看。[查看下载和权限说明](docs/android.md#共享下载与好友分组)

在相册、文件管理器或浏览器点「分享」，选择 **CIM**，搜索收件人或群聊。核对内容后可以加一句留言，再点「发送」。在聊天里点「＋」也能直接选照片、拍照或传文件。[查看手机操作](docs/android.md#从系统分享给-cim)

<p align="center">
  <img src="docs/mobile-media-tray.png" width="29%" alt="聊天输入框下方的相册、拍照和文件入口">
  <img src="docs/mobile-share.png" width="29%" alt="分享文件时选择收件人">
  <img src="docs/mobile-share-confirm.png" width="29%" alt="核对收件人和文件，添加留言">
</p>

## 从几万条消息里找回一条

进入会话先加载最近一页，向前翻看时再读更早的消息。搜索「合同」可以叠加文件类型和日期，点结果查看前后几条消息。读旧记录时有新消息，点「回到最新」继续聊天。

<p align="center">
  <img src="docs/history-dates.png" width="64%" alt="按日期筛选当前会话">
  <img src="docs/mobile-history.png" width="27%" alt="在手机上查找聊天记录">
</p>

<details>
<summary>查看手机与平板布局</summary>

![Android 横屏平板同时展示会话列表和聊天内容](docs/mobile-tablet.png)

手机上用底部导航切换会话、好友、群聊和共享。横屏平板有足够空间时会同时显示列表和聊天区。详见[手机与平板指南](docs/android.md)。

</details>

## 在聊天里查看文件

新附件会自动下载。单击图片可查看大图，单击视频封面即可播放。Windows 版内置 LibVLC，支持 MP4、M4V、MOV、MKV、WebM 和 AVI，可暂停、跳转和重播。音频可以用消息里的播放条收听。PDF、Office 文档和常见压缩包可以单击文件卡片，用系统默认应用打开。

<details>
<summary>查看聊天预览和拖放发送界面</summary>

![图片在消息中按原始比例显示](docs/media.png)

![拖入多个文件后确认接收人和文件清单](docs/send-files.png)

</details>

右键已保存的附件，可以复制文件、复制文件路径、打开所在文件夹或另存为。点左上角头像，在「个人设置 → 文件」更改保存位置。旧文件保留在原处。下载因掉线中断时，对方重新上线后最多自动重试两次，每次从头下载。详见[收发文件](docs/guide.md#收发文件)。

## 浏览局域网共享文件夹

左侧「共享」会列出正在分享文件夹的成员。点名字就能浏览目录，点图片可直接查看。Windows 版还能边读边播视频，拖动进度条就能跳到想看的片段。需要保留副本时再点「另存为」。

![在共享中选择局域网成员，浏览文件夹和预览视频](docs/shares.png)

每台电脑一次可以共享一个文件夹。开启后，**同一局域网中能连接到你的 CIM 用户都可以读取和保存其中的文件**。建议使用专用文件夹，放入准备分享的内容，结束后点「停止共享」。[查看操作说明](docs/guide.md#局域网文件夹共享)

## 把讨论搬到白板上

从私聊或群聊发起会议，最多 16 人。大家可以在同一块白板上画图、标注，也可以观看共享画面。主持人的电脑负责转发和同步，会议期间需要保持在线。

![两位成员在 CIM 协作白板上讨论桌面与移动端的布局](docs/meeting.png)

Windows 版支持会议语音和主动共享主屏幕，最高 1080p，目标 30 帧/秒。网络拥堵时自动降档，稳定后逐步恢复。Linux 版可参加白板会议和观看共享画面。

## 请好友远程协助

双方都升级到最新版后，在好友私聊里点「远程协助」进入一对一会议。需要帮助的一方用 Windows 版共享主屏幕，好友在共享画面点「申请控制」。切到需要协助的普通应用，确认顶部显示的应用名称，再点「允许控制」。

![好友会议中已获授权的协助界面，右侧可结束控制](docs/assistance.png)

共享的是整个主屏幕，请先关闭敏感内容。好友只能操作本次授权的前台窗口。随时点顶部「停止控制」或按 **Ctrl + Alt + F10** 撤销，结束画面分享请点「停止共享」。详见[好友远程协助](docs/guide.md#好友远程协助)。

## 使用前须知

- 建议只在可信的局域网使用。同一局域网的设备能看到昵称和设备 ID。连接使用双向 TLS，保存在电脑上的聊天记录和文件未加密。
- 如果大厅里只有自己，先确认另一台电脑已进入大厅，再检查访客 Wi-Fi、设备隔离和防火墙。详见[网络排查与本机资料](docs/network-and-data.md)。
- Linux 版需手动更新。各平台安装说明、消息提醒、文件管理和 Windows 好友远程协助见[使用指南](docs/guide.md)。

---

CIM 使用 .NET 11 和 Avalonia 开发，项目源码采用 [MIT 许可证](LICENSE)。[视频组件](packaging/windows/VideoLAN.txt)由 VideoLAN 提供，附带 [LGPL 2.1](packaging/windows/LGPL-2.1.txt) 许可文本。源码构建、回归测试和发布流程见[开发与打包](docs/development.md)。
