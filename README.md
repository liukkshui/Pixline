![轻幕 Pixline · 轻轻一截，随手一挂。](docs/images/pixline.svg)

<p align="center">
  <strong>Windows 上的截图晾衣绳</strong><br>
  截图、长图和文字便笺都挂在屏幕上沿。需要哪一张，就把它拖到聊天框、文档或桌面。
</p>

<p align="center">
  <a href="https://github.com/liukkshui/Pixline/releases/download/v1.3.1/Pixline-Setup-v1.3.1.exe"><strong>下载安装版 EXE</strong></a>
  &nbsp; · &nbsp;
  <a href="https://github.com/liukkshui/Pixline/releases/download/v1.3.1/Pixline-v1.3.1-win-x64-portable.zip"><strong>下载免安装版 ZIP</strong></a>
</p>

<p align="center">
  Windows x64 &nbsp; / &nbsp; v1.3.1 &nbsp; / &nbsp;
  <a href="https://github.com/liukkshui/Pixline/releases/latest">最新版本</a> &nbsp; / &nbsp;
  <a href="docs/版本更新总结.md">版本总结</a> &nbsp; / &nbsp;
  <a href="docs/guide.md">使用指南</a> &nbsp; / &nbsp;
  <a href="https://github.com/liukkshui/Pixline/issues">反馈问题</a>
</p>

## 先挂起来，等会儿一起用

比如要给同事报一个软件问题：先截报错弹窗，再截设置页。两张图都留在屏幕上沿，等你写好说明，再一起拖进聊天框。

| ① 截下来 | ② 看清楚 | ③ 拖出去 |
| :--- | :--- | :--- |
| 按 <kbd>Alt</kbd> + <kbd>Z</kbd> 框选。起点偏了？按住 <kbd>Alt</kbd> 移动整个选区。 | 移到屏幕顶边，悬停在卡片上按 <kbd>空格</kbd>，或双击预览。点「编辑」就能画箭头、打码。 | 直接向下拖出图片。按住 <kbd>Ctrl</kbd> 多选，再拖动其中一张，就能整批导出。 |

> 按 <kbd>Ctrl</kbd> + <kbd>Alt</kbd> + <kbd>T</kbd> 随时显示或隐藏晾衣绳。

## 不止一张截图

| 想做什么 | 在轻幕里这样做 |
| :--- | :--- |
| **截完整页** | 按 <kbd>Alt</kbd> + <kbd>C</kbd> 框住滚动区域。按 <kbd>A</kbd> 自动向下截网页，按 <kbd>Shift</kbd> + <kbd>A</kbd> 向上截聊天记录。 |
| **整理图集** | 把一张图拖到另一张上，看到「松开叠放」后松手。单击展开图集，右键可批量复制。 |
| **暂存文字** | 开启文字上绳后，复制的文字会变成便笺。在预览里直接修改，拖到桌面可保存为 `.txt`。 |
| **找回刚才的内容** | 打开历史记录，按图片、文字或已编辑筛选。用 <kbd>Ctrl</kbd> 多选、<kbd>Shift</kbd> 连选，再批量保存。 |

> **首次使用**：安装版按向导安装；免安装版请先完整解压，再运行 `Pixline.exe`。程序常驻系统托盘，右键托盘图标可打开设置或修改快捷键。

<details>
<summary><strong>图片存在哪里？退出后还在吗？</strong></summary>

历史记录用于当前会话，不是永久相册。默认的「智能缓存」会把图片临时写入本地磁盘以节省内存。也可以在「设置 → 存储与缓存」切换到「仅内存模式」。需要长期保留的内容，请在退出前另存。

</details>

<details>
<summary><strong>长截图提示「未接上」怎么办？</strong></summary>

往回滚一点，让前后画面有重叠，再慢慢滚动。聊天窗口只框消息区，避开侧栏和输入框。视频、动图或重复内容太多时，建议手动分段截图。[更多长截图技巧](docs/guide.md#长截图)

</details>

<details>
<summary><strong>从源码运行</strong></summary>

在 Windows 上安装 .NET 10 SDK，进入仓库根目录：

```powershell
dotnet build Sillshot.sln -c Release
dotnet run --project src/Sillshot -c Release
```

项目从 v1.3.0 起更名为轻幕 Pixline。解决方案和命名空间仍保留 `Sillshot`。

</details>

---

[MIT 许可](LICENSE) · 晾衣绳的创意与部分交互灵感来自 [Tendedero](https://github.com/alejandrobujan/tendedero)。轻幕是用 WPF 和 .NET 独立实现的 Windows 应用。
