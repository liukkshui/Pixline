![轻幕 Pixline · 轻轻一截，随手一挂。](docs/images/pixline.svg)

<p align="center">
  <strong>Windows 上的截图晾衣绳</strong> · 原名 Sillshot（窗拍）<br>
  截图、长图和文字便笺都挂在屏幕上沿。需要哪一张，就把它拖到聊天框、文档或桌面。
</p>

<p align="center">
  <a href="https://github.com/liukkshui/Sillshot/releases/download/v1.3.0/Pixline-Setup-v1.3.0.exe"><strong>下载安装版 EXE</strong></a>
  &nbsp; · &nbsp;
  <a href="https://github.com/liukkshui/Sillshot/releases/download/v1.3.0/Pixline-v1.3.0-win-x64-portable.zip"><strong>下载免安装版 ZIP</strong></a>
</p>

<p align="center">
  Windows x64 &nbsp; / &nbsp; v1.3.0 &nbsp; / &nbsp;
  <a href="https://github.com/liukkshui/Sillshot/releases/latest">最新版本</a> &nbsp; / &nbsp;
  <a href="docs/版本更新总结.md">版本总结</a> &nbsp; / &nbsp;
  <a href="docs/guide.md">使用指南</a> &nbsp; / &nbsp;
  <a href="https://github.com/liukkshui/Sillshot/issues">反馈问题</a>
</p>

## 先挂起来，等会儿一起用

写教程时，先把每一步都截下来。最后再打开文档，把图片按需要的顺序拖进去。中间即使又复制了链接，先前的截图也还在绳上。

| 第一步：截图 | 第二步：找图 | 第三步：用图 |
| :--- | :--- | :--- |
| 按 <kbd>Alt</kbd> + <kbd>Z</kbd>，拖出选区，松手就挂上去。 | 鼠标移到屏幕顶边，滚动滚轮翻看。也可以按 <kbd>Ctrl</kbd> + <kbd>Alt</kbd> + <kbd>T</kbd> 呼出或收起。 | 从绳上向下拖到目标窗口。需要画箭头或打码时，右键选择编辑。 |

## 不止一张截图

| 想做什么 | 在轻幕里这样做 |
| :--- | :--- |
| **截完整页** | <kbd>Alt</kbd> + <kbd>C</kbd> 框住滚动区域，按 <kbd>A</kbd> 自动向下，或 <kbd>Shift</kbd> + <kbd>A</kbd> 向上截聊天记录。 |
| **整理一组图** | 把一张图片拖到另一张上叠成图集，单击展开，滚轮翻看。 |
| **临时记下文字** | 开启文字上绳后，复制一段文字就能生成便笺。拖到桌面可保存为 `.txt`。 |
| **找回刚才的内容** | 在历史记录里按图片、文字或已编辑筛选。用 <kbd>Ctrl</kbd> 多选、<kbd>Shift</kbd> 连选，再批量保存。 |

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

项目从 v1.3.0 起更名为轻幕 Pixline。仓库名、解决方案和命名空间仍保留 `Sillshot`。

</details>

---

[MIT 许可](LICENSE) · 晾衣绳的创意与部分交互灵感来自 [Tendedero](https://github.com/alejandrobujan/tendedero)。轻幕是用 WPF 和 .NET 独立实现的 Windows 应用。
