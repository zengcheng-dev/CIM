# CIM 图标与项目链接

蓝色圆角底板里的 C 带有气泡尾部，右侧圆点代表同一网络中的另一台设备。图标由内置 image_gen 工具生成，Windows ICO 封装了从 16 到 256 像素的十种尺寸。应用、快捷方式和安装向导共用一套图形。Linux `.deb` 从 ICO 取出内置 PNG，按尺寸安装到 `hicolor` 主题目录，菜单图标名为 `cim`。

- [透明 PNG](../src/CIM.Desktop/Images/CIM.png)
- [Windows 多尺寸 ICO](../src/CIM.Desktop/Images/CIM.ico)

## GitHub 入口

电脑的「个人设置 → 关于」和手机的「关于与权限」使用相同的 GitHub 图标，点击打开 [zengcheng-dev/CIM](https://github.com/zengcheng-dev/CIM)。图形来自 GitHub 的 [Octicons](https://github.com/primer/octicons/blob/main/icons/mark-github-24.svg)，保留[原许可证](../packaging/Octicons-LICENSE.txt)。桌面与移动界面共用 [Icon.cs](../src/CIM.Desktop/Views/Icon.cs)。

## 图标制作记录

<details>
<summary>CIM 图标原始生成说明</summary>

Create one production desktop app icon for CIM, a modern peer-to-peer LAN messaging app, on an actual transparent background. Square canvas. A single rich electric azure-blue squircle tile with perfectly rounded corners, very subtly graded from #3B9CFF at top left to #1755EB at bottom right, nearly filling the square with about 4% transparent margin around all edges. Centered on this tile is an extremely simple bold white letter C whose lower left outer contour extends into a short curved chat bubble tail, fusing a chat bubble with the white C in one custom geometric shape. A single large white circular dot sits in the open space at the right of the C like a network connection point, with a clear blue gap to the C. Friendly but precise. Strong optical balance, thick rounded terminals, instantly recognizable at 16x16. No other letters, no words, no extra small details, no decorations, no shadows outside the icon, no border or additional backing plate. Straight-on flat graphic, no perspective, no mockup, no texture, no 3D gloss. Native alpha transparency outside the blue rounded tile.

</details>
