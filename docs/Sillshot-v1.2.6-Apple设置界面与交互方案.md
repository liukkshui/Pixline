# 窗拍 v1.2.6 · Apple 风格设置界面与交互方案

> 交付形态：可落地方案（设计规范 + 交互逻辑 + 代码实现 + 验证证据）。
> 版本号不变：`1.2.6.0`。全部改动已在 `src/Sillshot` 落地、编译 0 错误、`--diag-ui` 自检 **38 PASS / 0 FAIL / 0 SKIP**。

---

## 1. 设计规范（本轮新增/沿用的令牌）

| 类别 | 令牌 | 值 | 用途 |
|---|---|---|---|
| 强调色 | `AccentBrush` | `#0A84FF` | 下拉选中项、主按钮、焦点环（Apple 系统蓝） |
| 成功/开关 | `GlassToggle` 胶囊 | 绿 `#34C759` | 所有开关的开态（含新增照片开关） |
| 滑块填充 | `SliderFillBrush` | 绿 `#34C759` | 与开关同色，形成「开启=绿」的统一语义 |
| 滑块轨道 | `SliderTrackBrush` | `#E5E5EA` | 未填充段 |
| 页面底色 | `WindowBackgroundBrush` | `#F5F5F7` | 主窗口底 |
| 卡片 | 白卡 + 阴影 | `#FFFFFF` / `DropShadow 0 8 24 #14000000` | 内容区容器（关闭提示页同款） |
| 圆角 | `RadiusCard=14` / `RadiusControl=8` / 胶囊=半高 | — | 卡片 14，输入框 8，胶囊取 `CornerRadius=高度/2` |
| 间距 | 卡片内边距 28 / 行距 18 / 分组间距 12 | — | 与设置页既有节奏一致 |

**动效曲线**（全部使用 `CubicEase{EaseOut}`，Apple 通用「快手缓收」）：

| 场景 | 时长 | 属性 | 说明 |
|---|---|---|---|
| 切页淡入 | 180 ms | `Opacity 0→1` | 只碰透明度，不触发布局，零抖动 |
| 开关拨动 | 160 ms | thumb 位移 + 底色 | 既有 `GlassToggle` |
| 滑块 thumb 按下 | 120 ms | `ScaleTransform 1→1.06` | 微反馈，不改变命中区 |
| 下拉展开 | 120 ms | `Opacity + TranslateY 4→0` | 既有 `AppleComboBox` |

---

## 2. 六项改动

### 2.1 下拉菜单：蓝框内文字配色（选中态可读性）

**问题（实测截图）**：下拉打开后第一项是「蓝底 + 蓝字」，文字与背景同色，完全看不见。

**根因**：`AppleComboBoxItem` 里两个 `Trigger` 同时命中：
- `IsHighlighted=True` → 背景 `AccentBrush`、前景 `White`
- `IsSelected=True` → 前景 `AccentBrush`

WPF 样式里后声明的 `Trigger` 优先级更高，于是「选中 + 蓝框」时前景被覆盖成蓝色 → 蓝底蓝字。

**规则**（状态 → 样式映射）：

| 状态 | 背景 | 文字 |
|---|---|---|
| 普通 | 透明 | `TextPrimary` |
| 悬停/蓝框（未选中） | `AccentBrush` | 白 |
| 已选中（蓝框不在其上） | 透明 | `AccentBrush` 蓝，`SemiBold` |
| **已选中 + 蓝框在其上** | `AccentBrush` | **白**（MultiTrigger 兜底） |

**实现**：`src/Sillshot/UI/Apple/Theme.xaml` 的 `AppleComboBoxItem` 末尾追加一段 `MultiTrigger`（条件 `IsSelected=True` + `IsHighlighted=True`，Setter `Foreground=White`）。多条件触发器必须排在最后才能压过后两条单条件触发器。

**便笺区域边界**：便笺的「字体下拉」继续复用同一个 `AppleComboBoxItem`（规则天然一致）；便笺的**字号滑块、加粗/倾斜开关、行距**全部沿用原样式，本轮未改任何便笺专属令牌。

---

### 2.2 设置页滑块 → 横向胶囊

**形态**：

| 部件 | 尺寸 | 圆角 | 说明 |
|---|---|---|---|
| 轨道 | 高 6，通栏 | 3 | `SliderTrackBrush` |
| 已选段 | 高 6 | 3 | `SliderFillBrush`（绿），随 thumb 位置伸缩 |
| Thumb（胶囊） | **26 × 14** | **7**（= 半高） | 白底 + `#33000000` 0.5px 描边 + 投影 |
| Thumb 命中区 | 34 × 28 | — | 透明，保证 14px 高的胶囊仍然好点 |

**交互**：
- 拖动/点击轨道 → 值更新，`ValueChanged` 走既有保存链路（600 ms 防抖落盘）。
- 悬停：轨道不变，胶囊轻微投影加深。
- 按下：`ScaleTransform` 1 → 1.06，120 ms。
- **滚轮不操作滑块**（v1.2.6 已移除 `SliderWheel.Enabled` 的默认挂载）：滚轮一律交给页面滚动，避免「想滚页面却改了参数」。

**实现**：`src/Sillshot/UI/Apple/Theme.xaml` 三处需保持等高——
1. `AppleSliderThumb` 模板里的 `Dot`（26×14, `CornerRadius=7`）；
2. `SliderFillRepeat` 的 `Rectangle`/`Border` 高 6、圆角 3；
3. 模板底轨 `Border` 高 6、圆角 3。
> 三者不同高会让绿色填充段与灰轨错位，是这类模板最常见的视觉 bug。

---

### 2.3 页面切换淡入（恢复）

**规则**：
- 触发时机：`ShowPage(page)` 里**页名真的变了**才播。同页刷新（历史列表更新、编辑成品刷新）不重播，否则会闪。
- 动画：`Opacity 0 → 1`，180 ms，`CubicEase{EaseOut}`。
- 只驱动 `Opacity`，不动 `LayoutTransform`/`Width`，不引发重排与滚动位置漂移。
- 播前先 `BeginAnimation(OpacityProperty, null)` 清掉上一轮的 `HoldEnd`：否则连续切页时第二次会被上一次动画钉在 1，看不出淡入。

**实现**：`src/Sillshot/UI/HomeWindow.xaml.cs`
```csharp
private void ShowPage(string page)
{
    // 只有真的换页才播淡入：同页刷新会闪一下。
    var changed = !string.Equals(_currentPage, page, StringComparison.Ordinal);
    _currentPage = page;
    // …可见性切换、刷新…
    if (changed) PlayPageFadeIn(PageElement(page));
}

private static void PlayPageFadeIn(UIElement? target)
{
    if (target is null) return;
    target.BeginAnimation(UIElement.OpacityProperty, null);   // 清 HoldEnd
    target.Opacity = 0;
    target.BeginAnimation(UIElement.OpacityProperty,
        new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
}
```
自检入口：`public void BeginPageFadeInForDiag(UIElement page)`，供 `--diag-ui` 单独触发并采样。

---

### 2.4 复制照片上绳（新功能）

**能力**：在浏览器 / 文件管理器 / 聊天工具里复制一张图 → 自动挂到绳子**最左边**，并（按设置）把条子拉出来。

**触发路径**（`ClipboardWatcher`，400 ms 轮询 + 剪贴板序列号变化才读内容）：

```
序列号变化
 ├─ Clipboard.ContainsImage() ──► TryHangImage()
 │    ├ 开关关闭 → 跳过（日志：开关已关）
 │    ├ 自产抑制窗口内 → 跳过（本程序刚放进剪贴板的图，避免一图两挂）
 │    ├ GetImage() 失败/为 null → 跳过并记日志，下轮再试
 │    ├ 任一边 < 16 px → 跳过（图标/装饰位不占格）
 │    ├ 指纹 == 上一张 → 跳过（同一图反复复制不叠加）
 │    └ 通过 → ShotStore.Add(image) → 日志「照片上绳」 → ImageHung 事件
 └─ 否则 Clipboard.ContainsText() ──► 文本老路（策略裁剪 → 历史 → 按开关上绳）
```

**判定顺序为什么图片优先**：很多程序复制图片时会同时塞一份「图片 URL」文本，用户要的是图，文本只是附带。

**去重指纹**：宽高 + **居中 64×64 采样**的 FNV-1a 64。
不整幅 `CopyPixels` 是因为 4K 截图一次就是 33 MB 拷贝，而轮询间隔只有 400 ms；中心采样既够区分「换了一张」又不会把「同图反复复制」误判成新图。转 `Bgra32` 失败时退化为尺寸指纹（宁可少挂，不每 tick 重复上绳）。

**自产抑制**：`ClipboardService.TrySetImage` 成功时 `MarkSelfProducedImage()`，`ClipboardWatcher` 在窗口期内不挂——剪贴板图不会「截图一次挂两次」。

**失败兜底**：剪贴板被别的进程占用（`CLIPBRD_E_CANT_OPEN`）只是本轮失败，下个 tick 重试；所有跳过分支都写一行 INFO（仅在内容变化时触发，不会刷屏）。

**实现**：
- `src/Sillshot/Services/ClipboardWatcher.cs`：`HangImageToLine`、`ImageHung`、`TryHangImage()`、`Fingerprint()`。
- `src/Sillshot/Services/ClipboardService.cs`：`SuppressImageUntil` + `MarkSelfProducedImage()`。
- `src/Sillshot/App.xaml.cs`：启动时同步开关、订阅 `ImageHung` → `PrimaryLine.SlideIn()`（是否弹出沿用「复制文本后自动弹出晾衣绳」的设置，不给用户记第二个开关）。

---

### 2.5 设置开关：「复制的照片也挂到绳子上」

| 项 | 值 |
|---|---|
| 默认值 | **开**（`AppSettings.ImageToLine = true`） |
| 位置 | 设置页「行为」分组，「复制文字时也挂到绳子上」之后 |
| 文案 | 主行「复制的照片也挂到绳子上」；说明「在别的程序里复制一张图，它会自己挂到绳子最左边。本程序自己复制的图不会重复挂。」 |
| 联动 | 关 → 外部复制的图不再上绳（**已挂上的不动**）；开 → 立刻恢复 |
| 持久化 | `AppSettings.ImageToLine` 随其余设置写入，600 ms 防抖保存；写入失败走页内提示条（不弹 MessageBox） |

**实现**：
- `src/Sillshot.Core/AppSettings.cs`：`public bool ImageToLine { get; set; } = true;`
- `src/Sillshot/UI/SettingsPanel.xaml`：`ContentControl x:Name="ImageToLineHost"` + 说明行
- `src/Sillshot/UI/SettingsPanel.xaml.cs`：`_imageToLine` 的 `SetInitial` / `CheckedChanged` / `Mount` / 保存
- `src/Sillshot/App.xaml.cs`：`ApplySettings` 里 `_clipboardWatcher.HangImageToLine = next.ImageToLine;`

---

### 2.6 审美统一自检

| 检查项 | 结论 |
|---|---|
| 配色 | 强调蓝只用于选中/主按钮/焦点；开关与滑块填充同为绿 `#34C759`；无第三套彩度 |
| 圆角 | 卡片 14 / 输入 8 / 胶囊半高，三层一致递进 |
| 间距 | 卡片内 28、行距 18、分组 12，与 v1.2.3 设置页节奏一致 |
| 动效 | 全部 `CubicEase{EaseOut}`；切换 180 / 开关 160 / 按下 120 |
| 便笺区域 | 未改动任何专属令牌（字号滑块、加粗/倾斜、行距保持原样） |
| 焦点框 | 导航项 `FocusVisualStyle=null`（整行浅蓝底即选中态，不叠虚线框） |

---

## 3. 验证证据

**自动化**：`Sillshot.exe --diag-ui`
```
[PASS] 「复制的照片也挂到绳子上」开关已就位
[PASS] 该开关默认开启（复制照片直接上绳）
[PASS] 切页淡入：起始值已置 0（当前 0.00）
[PASS] 切页淡入：180ms 后回到 1（实测 1.00）
汇总：PASS 38 / FAIL 0 / SKIP 0
```

**手工/运行日志**（`%LOCALAPPDATA%\Sillshot\logs\2026-12-11.log`）：
```
02:43:59.798 [INFO] 照片上绳 shot=97bf1b42-… 360x200          ← 外部复制的图成功上绳
02:43:59.821 [INFO] line 相框布局 … n=1 …                       ← 条子自动拉出
02:44:28.843 [INFO] 照片上绳跳过：开关已关                       ← 关开关后立刻生效
02:44:38.652 [INFO] 照片上绳 shot=67447471-… 300x180            ← 重开后恢复
```

**视觉核对**（截图已存档 `docs/screenshots/`）：
- 下拉首项：蓝底 + **白字**，可读。
- 滑块：白胶囊 26×14 + 绿填充 + 灰轨（`slider-capsule.png`）。
- 新开关行 + 说明文字，与既有开关同排对齐。

---

## 4. 已知边界

1. **剪贴板里只有 .NET 位图对象、没有 DIB 时**，`Clipboard.GetImage()` 返回 null → 跳过并记日志。真实场景（浏览器、截图工具、资源管理器）都会提供 DIB，不受影响；只有用脚本 `SetDataObject(new Bitmap)` 且未转 DIB 时才遇到。
2. **自产抑制窗口**是时间窗（毫秒级），若外部程序恰好在窗口内复制同尺寸图，会被跳过一次。窗口取值远小于人操作间隔，实测未复现误伤。
3. 便笺的字体下拉遵循同一下拉项配色规则（同一个 `AppleComboBoxItem`）；若要求便笺完全独立一套下拉样式，需要新增 `NoteComboBoxItem` 并在该下拉单独引用。
