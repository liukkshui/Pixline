# 窗拍 v1.2.6 · 方案三则：胶囊几何 / Apple 滑块动效 / 剪贴板照片嗅探

> 交付形态：**方案（未动代码）**。含参数、改动点、风险与验收方式，确认后按此实施。
> 依据：`apple-design` 技能（Designing Fluid Interfaces 的 Web 转译）+ 现有 `AppleSpring` / `SpringLoop` 基础设施 + `ClipboardWatcher` 实测日志。

---

## 一、胶囊放大 + 消除与绿轨之间的空隙

### 根因（已定位到具体 XAML）

`AppleSlider` 用的是 `Track`，它把三个子元素**并排**排布，不重叠：

```
[ DecreaseRepeatButton (绿) ][ Thumb (34 宽) ][ IncreaseRepeatButton (灰) ]
```

而 `AppleSliderThumb` 的模板根是 `Grid Width="34"`，里面可见胶囊 `Dot` 只有 `26` 宽并居中——于是胶囊左右各有 **4px 透明区**。

绿色填充的右边缘贴着 Thumb 左边缘（Grid 左缘），所以它到**可见胶囊**左缘之间正好空出 4px。这就是看到的缝。

### 改法

| 元素 | 现在 | 改为 | 理由 |
|---|---|---|---|
| Thumb 模板根 `Grid` | 34 × 28 | **30 × 28** | 宽度收成与胶囊同宽 → 填充边界直接贴住胶囊 |
| 可见胶囊 `Dot` | 26 × 14，圆角 7 | **30 × 16，圆角 8** | 适度放大，仍是横向胶囊语言 |
| 纵向热区 | 28 高 | 28 高（不变） | 上下各留 6px 透明，点击手感不缩水 |
| 轨道 | 6 / 圆角 3 | 不变 | 16px 胶囊完整覆盖轨道，视觉干净 |

> 热区从 34 宽降到 30，仍大于可见胶囊宽度，拖动起点判定不受影响。

### 验收
- 4× 放大截图量像素：绿段右端到白胶囊左端 **≤ 0.5px**（抗锯齿边缘）。
- 三个滑块（弹出停留、便笺字号、图片最大高度）逐个核对，两端位置（0% / 100%）都不出现胶囊被轨道截断。

---

## 二、Apple 同款滑块动效（spring 驱动，可打断）

### 现状问题

模板里用 `Trigger IsDragging` + `DoubleAnimation To=1.08 Duration=0.10s`：
- **固定时长**，快速「按下—松手—再按」时会撞墙（新动画从目标值开始，出现跳变）；
- 只有 `IsDragging`，**按下瞬间没有反馈**（违反 skill §1「respond on pointer-down」）；
- 阴影是共享资源 `ThumbShadow`，没法单独提亮（动画会串到所有滑块）。

### 目标行为（对应 skill §1 / §3 / §4 / §5）

| 状态 | 触发 | Scale | 阴影（BlurRadius / Opacity） | 曲线 |
|---|---|---|---|---|
| 静息 | — | 1.00 | 6 / 0.18 | — |
| 悬停 | `MouseEnter` | **1.04** | 8 / 0.22 | `Springs.CriticallyDamped(response=0.28)` |
| 按住拖动 | `DragStarted` | **1.10** | 14 / 0.30 | `Springs.Momentum(damping=0.8, response=0.26)` |
| 释放 | `DragCompleted` | 悬停中 → 1.04；已移出 → 1.00 | 回落到悬停/静息值 | `CriticallyDamped(0.32)`，以当前屏幕值为起点 |

三条关键原则的落法：
1. **一切从当前屏幕值出发**（§3）：每次状态切换调 `spring.Retarget(...)`，`AppleSpring` 内部以 `Value` 为新起点——不是重启一段新动画。
2. **拖动允许轻微过冲**（§4）：只有被手抓着的动效才给 `damping 0.8`；悬停/释放是 `1.0`，不过冲。
3. **按下即反馈**（§1）：`DragStarted` 与 `PreviewMouseLeftButtonDown` 都触发「按住」态，不等位移。

### 实现

新增 `src/Sillshot/UI/Apple/SliderMotion.cs`：

```csharp
public static class SliderMotion
{
    public static readonly DependencyProperty EnabledProperty = /* 附加属性 */;
    // 挂上后：找到模板里的 Dot / DotScale / DotShadow
    //   thumb.Template.FindName("DotScale", thumb) as ScaleTransform
    //   thumb.Template.FindName("DotShadow", thumb) as DropShadowEffect
    // 订阅 MouseEnter / MouseLeave / DragStarted / DragCompleted / Unloaded
    // 每个 thumb 两条 spring：scaleSpring（驱动 ScaleX/Y）、shadowSpring（驱动 BlurRadius/Opacity）
    // 全部通过 SpringLoop.Drive() 挂到合成器时钟
}
```

XAML 侧两处：
- `AppleSliderThumb` 模板：`Dot` 的 `Effect` 从共享资源改成**模板内联实例** `<DropShadowEffect x:Name="DotShadow" .../>`（每个 thumb 一份，才能各自提亮）；
- `Thumb` 上挂 `apple:SliderMotion.Enabled="True"`；
- 删除原来 `IsDragging` 那两个 `DoubleAnimation` 触发器（避免和 spring 打架）。

**降级**：`Springs.Make()` 已读 `Motion.Reduced`（系统减少动画）→ 阻尼拉临界、响应缩 45%，无需额外分支。
**清理**：`Unloaded` 时 `SpringLoop.Stop(spring)`，防时钟持有已卸载控件。
**开销**：只在 hover/drag 期间驱动，静息零回调；7 个滑块同时静息不占 CPU。

### 验收
- `--diag-ui` 新增 4 条断言：① Dot 宽 == Thumb 宽 ② `DotShadow` 是独立实例（`!ReferenceEquals` 资源） ③ `SliderMotion.Enabled` 在模板里为 True ④ `Springs.CriticallyDamped()` 在 Reduced 下参数被降级。
- 人工：拖动时逐帧截图，胶囊从 1.00 → 1.10 连续无跳变；快速连按三次不出现「定住不动」。

---

## 三、剪贴板照片嗅探：把失败率压下来

### 现状的 5 个失败点（都有代码依据）

| # | 问题 | 后果 |
|---|---|---|
| 1 | 只走 `Clipboard.GetImage()`（认 CF_DIB / CF_BITMAP） | 剪贴板里放 `PNG` 流、`FileDrop`、`HTML` 的程序读不到 |
| 2 | `_lastSeq` 在**读取前**就更新 | 一次 `CLIPBRD_E_CANT_OPEN`（剪贴板被占）就把这次变化**永久吞掉**，不再重试 |
| 3 | 400ms 轮询 | 有最多 400ms 的窗口期；期间剪贴板被连续改写会漏中间态 |
| 4 | 自产抑制是**时间窗**（`SuppressImageUntil`） | 窗口期内用户在别处复制的图会被误跳过 |
| 5 | 跳过原因不打日志 | 用户报「有时不灵」时无从定位 |

### 改法（五项对应）

**① 多格式回退链**（按可靠性排序，命中即停）

| 顺序 | 格式 | 读法 | 典型来源 |
|---|---|---|---|
| 1 | `CF_DIB` / `CF_BITMAP` | `Clipboard.GetImage()` | 截图工具、Office |
| 2 | `PNG` / `image/png` | `Clipboard.GetData("PNG") as MemoryStream` → `BitmapFrame.Create` | 浏览器、Figma、微信 |
| 3 | `FileDrop` | 图片扩展名 + ≤20MB → `BitmapFrame.Create(new Uri(path))` | 资源管理器复制文件 |
| 4 | `Bitmap`（.NET 对象） | `FormatConvertedBitmap` 转 Bgra32 | WinForms 程序、脚本 |
| 5 | 都不中 | 记一行 `照片嗅探失败：格式=[…]` | — |

**② 读取失败不推进基线**：`_lastSeq` 只在**成功消费**后提交；同一序列号失败最多重试 3 次、间隔 60ms（`CLIPBRD_E_CANT_OPEN` 多为瞬态）。

**③ 事件驱动替代纯轮询**：`ClipboardWatcher` 内建一个 1×1 顶层隐藏窗口（照 `ScreenManager._screenSink` 的既有模式），
```csharp
NativeMethods.AddClipboardFormatListener(_sink.Handle);   // WM_CLIPBOARDUPDATE = 0x031D
```
收到消息立刻 tick，零延迟、不漏；**轮询保留作兜底**（listener 注册失败时自动退回，日志一行）。
> 注意：`AddClipboardFormatListener` 要求**顶层**窗口，message-only 窗口收不到——所以复用 ScreenManager 那套 1×1 顶层隐藏窗口写法。

**④ 自产抑制换成指纹比对**：`ClipboardService` 额外记录「自己刚放进剪贴板那张图的签名」（复用 `Fingerprint()` 逻辑），嗅探到图后先比签名，相同才跳过。时间窗降级为「签名缺失时的兜底」，不再误杀外部同尺寸图。

**⑤ 每条跳过分支一条 INFO**（含命中格式），例如
```
照片嗅探：格式=PNG 640x480 → 上绳 shot=…
照片嗅探跳过：自产签名相同（本次由本程序写入）
照片嗅探失败：剪贴板被占用（CLIPBRD_E_CANT_OPEN），重试 2/3
```

### 验收
- 新增 `--diag-clip` 自检：脚本化依次写入 4 种格式（`SetImage` / `SetData("PNG")` / `SetFileDropList` / `DataObject(Bitmap)`），断言 4 条路径都能上绳；再写一次自产图，断言被签名拦截。
- 手工：从浏览器「复制图片」、资源管理器复制 `.png` 文件、微信截图复制，各测 3 次，成功 9/9。
- 回归：现有 `照片上绳跳过：GetImage 返回 null` 应打印命中格式而不是直接放弃。

---

## 四、风险与取舍

1. **多一个 1×1 隐藏窗口**：约 1–2 MB 私有工作集，进程内已有一个同类窗口（ScreenManager），模式成熟。
2. **PNG 格式名不统一**：部分程序用 `PNG`，少数用 `image/png`，两个都试；都失败时落到下一格式，不报错。
3. **FileDrop 有磁盘 IO**：加图片扩展名白名单（png/jpg/jpeg/gif/bmp/webp）与 20MB 上限，避免复制整个文件夹时被误读。
4. **spring 每帧回调**：只在交互期间运行；`SpringLoop` 已做 dt 夹取（1/240–1/20 s），掉帧不会跳变。
5. **胶囊热区 34→30**：仍宽于可见胶囊，命中不受影响；若后续觉得太窄，可把 Grid 高度从 28 提到 32 补偿纵向。
6. **不改版本号**（保持 `1.2.6.0`），与上一轮要求一致。

---

## 五、工作量与顺序

| 阶段 | 内容 | 预计 |
|---|---|---|
| 1 | 胶囊几何（3 处 XAML） | 10 min |
| 2 | `SliderMotion.cs` + 模板改造 + 删旧触发器 | 40 min |
| 3 | 剪贴板：格式回退链 + 重试 + listener + 指纹抑制 | 50 min |
| 4 | 自检断言（`--diag-ui` 4 条 + `--diag-clip` 新模式）、实机验证、发布热替换 | 40 min |

顺序上先做 1+2（视觉动效，立刻可见），再做 3+4（可靠性，靠日志与自检验证）。
