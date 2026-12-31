<p align="center">
  <img src="src/CIM.Desktop/Images/CIM.png" width="80" height="80" alt="CIM">
</p>

<h1 align="center">CIM · 局域网即时通讯与协作工具</h1>

<p align="center">
  用手机给电脑传照片，和家人聊天，或请朋友一起看屏幕。<br>
  设备连上同一个路由器，打开 CIM 就能用。无需注册，也不用搭服务器。
</p>

<p align="center">
  <a href="#选择设备"><strong>下载安装</strong></a>　·　
  <a href="docs/guide.md">使用指南</a>　·　
  <a href="docs/android.md">手机与平板</a>　·　
  <a href="docs/network-and-data.md">连接问题</a>
</p>

## 选择设备

给每台要用的设备都装上 CIM。电脑可以插网线，手机连同一路由器的 Wi-Fi。就算宽带断了，只要设备之间还能互相访问，聊天和传文件就能继续。

| 你的设备 | 下载 v2.0.1 | 怎么安装 |
| --- | --- | --- |
| Windows x64 电脑 | [下载安装程序](https://github.com/zengcheng-dev/CIM/releases/download/v2.0.1/CIM-2.0.1-win-x64-Setup.exe) | 双击 EXE，按提示确认管理员权限 |
| 安卓手机或平板 | [下载 APK](https://github.com/zengcheng-dev/CIM/releases/download/v2.0.1/CIM-2.0.1-android.apk) | 在浏览器下载列表里点开安装。支持 Android 8.0 及以上的 ARM64 和 x86_64 设备 |
| 银河麒麟、Ubuntu、Debian 电脑 | [下载 DEB](https://github.com/zengcheng-dev/CIM/releases/download/v2.0.1/CIM-2.0.1-linux-x64.deb) | 用系统安装器打开，适用于 x64 电脑 |
| Linux x64 便携版 | [下载压缩包](https://github.com/zengcheng-dev/CIM/releases/download/v2.0.1/CIM-2.0.1-linux-x64.tar.gz) | 解压到空目录，运行 `./CIM.Desktop` |

已经装过 CIM？直接覆盖安装即可。**安卓手机别先卸载**，卸载会清掉这台手机里的聊天记录和附件。

## 把手机里的照片传到电脑

1. 手机和电脑上分别打开 CIM，取两个好认的名字，比如「我的手机」和「家里的电脑」。
2. 打开手机相册，选好照片，点「分享」，选择 **CIM**。
3. 选「家里的电脑」，核对照片后点「发送」。电脑会自动接收。右键照片，点「打开所在文件夹」就能找到原图。

<p align="center">
  <img src="docs/mobile-share.png" width="29%" alt="分享到 CIM，选择接收设备">
  <img src="docs/mobile-share-confirm.png" width="29%" alt="核对接收人和文件再发送">
  <img src="docs/mobile-media-tray.png" width="29%" alt="在聊天里直接选照片、拍照或传文件">
</p>

从电脑发到手机也很简单。把文件拖进聊天框，点「发送」。手机上点一下就能查看，想在文件管理器里留一份，**长按附件，选「保存到下载」**。单个文件最大 16 GiB。传完前请保持两端在线。

## 找人聊天

点「好友」，在「局域网成员」里选一个人就可以私聊。想和几个人单独聊，点「＋」建群。**同一局域网里在线的 CIM 用户都能看到大厅消息**，发私人照片或文件前记得核对聊天对象。

![电脑上的局域网大厅、会话列表和文件消息](docs/chat.png)

给常联系的人[加个备注](docs/guide.md#备注与头像)，以后用备注就能搜到。电脑右键会话、手机长按会话，可以置顶或取消置顶。

想找上个月收到的照片？进聊天页点放大镜，选日期和文件类型，点结果就能回到[当时的聊天](docs/guide.md#查找聊天内容)。

## 一家人挑照片，只下载喜欢的几张

在电脑的「共享」里选一个文件夹。其他设备打开 CIM，就能浏览里面的文件，按需保存。别人不能改你的原件。

![浏览另一台电脑共享的文件夹](docs/shares.png)

**同一局域网内能连接到你的 CIM 用户都可以查看和下载。** 建议单独建一个文件夹，只放打算公开的内容。分享完记得点「停止共享」。

## 一起看屏幕、画白板

在电脑的私聊或群聊里点「发起会议」，对方接受邀请后就能加入。Windows 可以分享主屏幕和语音，Linux 可以观看画面、一起画白板。手机和平板暂不支持参会。

![在会议白板上一起画图](docs/meeting.png)

需要朋友帮你操作 Windows 电脑时，在好友私聊中选择[远程协助](docs/guide.md#好友远程协助)。对方能看到整个主屏幕，先收好私人信息。允许控制后，对方只能操作你确认的窗口。点「停止控制」或按 **Ctrl + Alt + F10** 就能收回控制权。

## 常见问题

**找不到另一台设备？** 先看看两边是否都进入了 CIM。手机不要连访客 Wi-Fi，电脑防火墙需要允许 CIM 访问专用网络。[逐步排查连接](docs/network-and-data.md)

**换台手机还能看到以前的消息吗？** 聊天记录和文件保存在各自设备上，没有云端副本。取相同昵称也不会同步记录。离线期间的消息不会补发。重要文件记得[另存或备份](docs/network-and-data.md#备份与清理)。

**怎么更新？** 启动时会检查新版，也可以点「个人设置 → 关于 → 检查更新」，手机上叫「关于与权限」。确认后，CIM 从 GitHub 下载安装包并校验，再交给系统安装。旧版安卓如果打不开聊天里的 APK，用上方下载链接在浏览器里打开。无法联网时，可以先用别的设备[下载安装包](https://github.com/zengcheng-dev/CIM/releases/latest)，再拷过去安装。

---

[版本记录](https://github.com/zengcheng-dev/CIM/releases) · [网络与隐私](docs/network-and-data.md) · [开发与打包](docs/development.md) · [MIT 许可](LICENSE) · [视频组件](packaging/windows/VideoLAN.txt) · [GitHub 图标许可](packaging/Octicons-LICENSE.txt)
