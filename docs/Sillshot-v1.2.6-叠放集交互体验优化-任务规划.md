# 图片叠放集交互体验优化 · 任务规划

> 基线：Sillshot v1.2.5
> 涉及文件：`src/Sillshot/Line/StackPeg.cs`（628 行）、`src/Sillshot/Line/PegView.xaml.cs`、`src/Sillshot.Core/Physics/Pendulum.cs`、`src/Sillshot.Core/Spring.cs`、`src/Sillshot/Line/ExpandViewport.cs`、`src/Sillshot/Services/ShotDragService.cs`、`src/Sillshot/Line/LineWindow.xaml.cs`
> 面向：研发与设计协作；每项优化均给出实现要点与可验收标准

---

## 一、问题清单

| # | 问题 | 代码级根因 | 影响面 | 优先级 |
|---|---|---|---|---|
| P1 | 叠放组没有单张那种物理摆动 | `StackPeg.cs` 全文无 `Pendulum` / `Sway` / `Spring` 引用；摆动逻辑只存在于 `PegView`（`_pendulum = new Pendulum(-0.26, 0.6, 1.3, 0.30) { Gravity = 9.81 }`，`MaxSwayAngle = 30`，`Nudge(v) => _pendulum.Kick(v)`）。组是一个静止的 `Border`，连挂上新图都不抖 | 全部叠放态视觉一致性；用户第一眼判定"这不是同一套东西" | P0 |
| P2 | 打开（展开）动画卡顿且到不了底 | ①`Expand()` 走 `LayoutExpanded()` → 改 `Width/Height/Margin` 触发整条绳带重排，再 `PlayExpandAnimation()` 用 `CubicEase EaseOut` 逐张 stagger，重排与动画同帧竞争；②`ExpandViewport` 把展开限制在可见窗口内（`Count` / `HiddenBelow` / `Offset`），成员数超窗口就只铺一部分，视觉上"铺到一半停住"；③`Collapsing` 期间 `DispatcherPriority.Input` 定时器吞 120 ms 输入 | 每次展开都可见 | P0 |
| P3 | 展开后无法拖单张去单独保存/查看 | `StackPeg` 把成员统一设成 `IsHitTestVisible = false`（手势归组），命中判定退化为按行号 `row = floor((p.Y - FrameTop) / ExpandStep())` 且只用于"点第一张收起"；右键菜单只有整组四项：`展开/收起叠放`、`全部另存为`、`复制全部`、`拆开叠放`、`移除整组` —— 没有任何"取这一张"的通道 | 展开态核心可用性缺失，展开变得没意义 | P1 |
| P4 | 收起态拖出只能整摞拿，不支持批量保存/发送 | 收起态只有 `StackDragReleaseDistance = 40` → `StackDragRequested(gid)` 一个出口；批量保存必须右键 → `SaveAll(gid)` → `FolderBrowserDialog` 逐张写盘，批量"发送"完全没有入口 | 高频动作多绕 2~3 步，且无处可发 | P1 |

依赖关系：P1 独立可并行；P2 必须在 P3 之前（P3 依赖展开态尺寸稳定）；P4 依赖 P3 抽出统一的"组→成员"取件接口。

---

## 二、P0 · 物理摆动继承

### 优化目标

叠放组在"挂上新图""整组拖出回弹""展开/收起落位"三种时机的摆动，与单张照片是同一套物理，肉眼不可区分；组比单张重，允许幅度略小、周期略长，但不允许静止、不允许抖动穿帧。

### 实现要点

1. **抽公共摆动宿主**：把 `PegView` 里 `_pendulum` / `_pullSpring` / `Step()` / `Nudge()` 的逻辑提炼为 `SwayHost`（`src/Sillshot/Line/SwayHost.cs`），由 `PegView` 与 `StackPeg` 共同持有，避免复制第二份积分器。
2. **组参数按"重量缩放"**，仍用真实单摆方程 `α = -(g/L)·sinθ - c·ω`：
   - 单张（现状）：`θ0 = -0.26 rad`、`ω0 = 0.6 rad/s`、`L = 1.3`、`c = 0.30`、`MaxSwayAngle = 30°`。
   - 组（新增）：`θ0 = -0.26`、`ω0 = 0.6 × 0.7 = 0.42`、`L = 1.7`、`c = 0.26`，摆幅上限 `MaxSwayAngle × 0.6 = 18°`。L 从 1.3 提到 1.7 使周期 × √(1.7/1.3) ≈ 1.14，符合"更重、更慢"的直觉；c 略降让衰减尾段仍可辨。
   - 组按成员数微调：`L = 1.7 + 0.08 × min(n, 6)`，`MaxSway = 18° × (1 - 0.06 × min(n-2, 4))`（2 张 18°、6 张 ≈ 13.7°），避免 8 张的组甩出画面。
3. **组摆动作用在整组 `RenderTransform`**（`RotateTransform`，圆心 `(0.5, FrameTop + ClipHeight/2) / Height`，复用 `PegView.xaml.cs:326` 的同一套重心算法），**不作用在单个成员**上；成员保持展开时的固定偏移，展开态下组不摆（避免多层视觉打架），只在收起态与 Collapsing 期摆。
4. **挂载挂钩**：`LineWindow` 每次 `RegisterStackPeg` 成功后调 `stack.Nudge(0.42)`；`Expand()` 开场 `Nudge(-0.2)`，`Collapse()` 落位 `Nudge(0.25)`；整组拖出结束时按拖拽速度注入 `Nudge(clamp(v/1200, 0.1, 0.8))`。
5. **阴影跟随**：复用 `PegView.UpdateShadowFromSway(double angle)` 的 `|angle| / MaxSwayAngle` 归一化，组用组的上限归一。
6. **单帧只跑一个积分器**：`AnimationNeeded` 已由 `LineWindow` 统一 ticker 驱动（日志 `ticker settled device= target= slideY=`），组主动摆动一律走同一 ticker，禁止自建 `CompositionTarget.Rendering` 订阅。
7. **静止判定与单张同阈值**：`|θ| < 0.03 rad && |ω| < 0.05` 才落 `settled`，与 `Pendulum.Step` 完全一致，避免组比单张多烧几百帧。

### 验收标准

- 组摆动与单张并排对比录像：起始角速度差异 ≤ 15%，衰减到静止的帧数差 ≤ 6 帧。
- 叠放 2 / 4 / 8 张三档：`MaxSway` 实测峰值分别落在 18° ± 1.5°、16° ± 1.5°、14° ± 1.5°。
- 静止后 CPU 占用回落到与"静止单张"同级（任务管理器 3 s 采样，差 ≤ 0.3%）。
- 展开态下组 `Sway.Angle` 恒为 0。

---

## 三、P0 · 打开动画流畅到底

### 优化目标

从点击到全部成员铺开，满帧、无卡顿、一到底不半途停住；用户能一次看到整组。

### 实现要点

1. **解掉重排与动画的同帧竞争**：`Expand()` 先按目标尺寸完成一次 `Measure + Arrange`（同步、不触发外层绳带重排），把每张成员 `Canvas.Top` 一次性算好；随后动画**只改 `TranslateTransform.Y`**，绝不改 `Height` / `Margin` / `Canvas.Top`。外层绳带高度在动画开始前一次性设定目标值，动画期间不再变。
2. **一到底**：展开态取消 `ExpandViewport` 的窗口化裁剪（`Expand()` 内 `_viewport.Reset()` 后不再按可见窗口限制 `Count`），改为按成员数全量铺开；组高度允许超出绳带可视区，由现有滚轮钩子（`LineWindow` `OnShelfMouseWheel`，日志 `滚轮滚动 viewOffset=…/…`）纵向滚动兜住。`HiddenBelow > 0` 在展开态必须为 0。
3. **曲线与时长**：stagger 28 ms/张，单张 180 ms，`CubicEase(EaseOut)` 保留；总时长 = `180 + 28 × (n-1)`，5 张 292 ms、8 张 376 ms；上限 420 ms，超 8 张后压缩 stagger 到 `(420 - 180) / (n-1)`。
4. **收起反向**：沿用 `CollapseAnimMs = 120`，但把 `Collapsing` 的"吞输入"从定时器改成动画 `Completed` 回调驱动状态回 `Collapsed`，彻底消除"120 ms 内点击被丢"的窗口（这正是 v1.2.5 点不开的同类坑）。
5. **降负载**：展开动画期间冻结组外其它 `PegView` 的摆动积分（`Freeze()` 已具备），并把非成员缩略图降到已有缓存分辨率，避免解码抢帧；若单帧 > 16.7 ms 连续 3 帧，动画自动降级为"直接落位 + 淡入 120 ms"。
6. **首帧预算**：`Expand()` 内不做任何磁盘 I/O 与 `BitmapSource` 解码（成员图已在 `Shot` 上缓存）；`LayoutExpanded` 的循环内禁止 `Log.Debug` 拼字符串，日志移到动画启动后一次性输出。

### 验收标准

- 2 / 4 / 8 张三档各 30 次展开，`RenderFrameRate` 采样：均值 ≥ 58 fps，单帧 > 33 ms 的次数 ≤ 1%。
- 展开完成到最后一个成员 `Opacity == 1 && IsSettled` 的耗时：5 张 ≤ 320 ms，8 张 ≤ 420 ms（`Stopwatch` 打点，日志可复核）。
- 展开后 `_viewport.HiddenBelow == 0`、`_viewport.Count == _memberIds.Count`（诊断断言）。
- 展开态滚轮可从第一张滚到最后一张，滚到底不出现"半张卡在边缘"的常驻残影。
- 收起后连续快速点击 5 次，展开/收起各成功命中，无一次丢失（回归 v1.2.5 的丢点击问题）。

---

## 四、P1 · 展开态单张拖出

### 优化目标

展开后能直接按住任意一张拖出来，用于单独保存、单独查看、单独发送；拖出后组自动补齐剩余成员，不留空洞。

### 实现要点

1. **成员恢复命中**：`Expanded` 态把成员 `IsHitTestVisible = true`，`Collapsed` 态设回 `false`（组统一接管单击/右键）。取消当前"按行号猜"的兜底判定，改由真实命中确定成员，行号判定仅保留给"点顶卡收起"这一条路径。
2. **拖出手势走 OLE `DragDrop`，不走鼠标捕获**：`StackPeg.cs` 在 v1.2.5 已删除全部 `CaptureMouse()` —— 条子是 `WS_EX_NOACTIVATE` 分层窗口，捕获随时被抢。成员上判定"按下后位移 ≥ 24 px"即调用 `System.Windows.DragDrop.DoDragDrop(dragSource, dataObject, DragDropEffects.Copy)`，`DataObject` 同时挂 `DataFormats.FileDrop`（临时 png / 临时 txt 路径）与 `DataFormats.Bitmap`，让桌面、资源管理器、微信/QQ 输入框、Office 都能接。
3. **单独查看**：拖出阈值内、按住 ≤ 900 ms 的单击 → 打开单张大图预览（复用编辑器的只读预览路径）；双击 → 进编辑器。单击/双击用 `_pressAt` + 计时窗区分，与现有 `StackClickMaxHoldMs = 900` 同一套判据。
4. **接口**：新增 `StackPeg.MemberDragRequested(Guid shotId, Point screenPoint)` 与 `StackPeg.MemberActivated(Guid shotId)`；`LineWindow` 收到后调 `ShotDragService` 的单张拖出通道（当前 `ShotDragService` 在 `src/Sillshot/Services/ShotDragService.cs`，需补 `BeginSingle(Guid)` 分支）。
5. **组自动补齐**：成员被拖出后由 `ShotStore` 侧解除该成员与组的绑定（已有 `Unstack(gid)` 的逆操作，新增 `DetachMember(gid, shotId)`）；成员数降到 1 时组自动 `Unstack` 并 `Collapse(instant: true)`，不留单张假组。
6. **拖出中视觉**：被拖成员 `Opacity = 0.35` 原位留影，收起后空位由下方成员上移 180 ms 补齐（`CubicEase`），位移只走 `TranslateTransform`。

### 验收标准

- 展开 3 / 8 张，逐张拖到桌面：每张都生成独立文件，文件名符合 `shot-yyyyMMdd-HHmmss-n.png` 规则，8 张全成功、无一张拖成整组。
- 拖到微信输入框：粘贴区出现单张图片，不是整组。
- 单独拖出后组内剩余成员数正确，剩余 1 张时组自动解散（`IsGroupAlive == false`）。
- 展开态单击成员 → 大图预览；双击 → 编辑器；两者与"点顶卡收起"互不误触，连续 20 次无误判。

---

## 五、P1 · 收起态批量拖出

### 优化目标

收起态按住整摞往下拖，直接得到"全部保存"或"全部发送"，不必先进右键菜单。

### 实现要点

1. **保留整组拖出**：`StackDragReleaseDistance = 40` 的整摞拖出不变，但把出口从"只拖组"扩成"整组拖出一个 `DataObject`，内含全部成员的 `FileDrop` 路径"。
2. **落点决定语义**（不弹对话框，靠落点）：
   - 拖到文件夹 / 桌面 → 全部另存到该目录（`SaveAll` 现逻辑复用，去掉 `FolderBrowserDialog` 改为直接用落点目录）。
   - 拖到微信 / QQ / TIM 等消息窗口 → 全部作为多张图一起发送（`FileDrop` 多文件，对方一次收到整组）。
   - 拖到编辑器区域 → 打开整组展开（等价现右键"展开叠放"）。
   - 落点无法识别 → 退回右键菜单式确认，不静默丢数据。
3. **拖出反馈**：拖起 40 px 内显示徽标计数（现成 `_badgeText`）与"n 张 · 全部保存 / 发送"提示条；`GiveFeedback` 里按落点切换光标（`DragDropEffects.Copy` / `Link`），落点不支持时 `None` 并让光标明确拒绝。
4. **零重复实现**：`SaveAll(gid)` 拆成 `SaveAllTo(Guid gid, string dir)`（纯落盘，无 UI）与右键入口（保留选目录）；批量发送新增 `SendAll(Guid gid)` 走同一条 `FileDrop` 组装逻辑，两者共用 `BuildGroupDataObject(gid)`。
5. **临时文件生命周期**：`FileDrop` 需要真实路径，落盘到 `%TEMP%\Sillshot\drag\<gid>\`，拖放结束后延迟 5 min 清理（现有启动清理逻辑已会删 24 h 前的临时文件，扩一条 5 min 规则）。
6. **多文件数量上限**：超过 30 张只发前 30 张并在提示条标注"已取前 30 张"，避免 OLE 数据对象过大导致目标应用卡死。

### 验收标准

- 收起态拖 3 / 8 / 30 张到桌面：文件数分别 3 / 8 / 30，逐张可打开、无损坏。
- 拖到微信输入框：一次发出多条图片（8 张分 8 条或合并发送均可，但不得只发 1 张）。
- 拖到资源管理器文件夹：直接落盘到该文件夹，全程零弹窗。
- 拖到不支持拖放的窗口（记事本正文区）：光标显示禁止，松手后原组完整保留，无丢失。
- 整组拖出后再拖入编辑器：等价展开，成员数与拖出前一致。

---

## 六、验收标准汇总

| 项 | 量化 / 行为标准 | 验证方式 |
|---|---|---|
| 摆动一致性 | 起始角速度差 ≤ 15%，静止帧数差 ≤ 6 帧；峰值 18° / 16° / 14°（2 / 4 / 8 张） | 并排录像逐帧对比 + `Sway.Angle` 打点 |
| 摆动性能 | 静止后 CPU 增量 ≤ 0.3% | 任务管理器 3 s 采样 |
| 展开帧率 | 均值 ≥ 58 fps，> 33 ms 帧 ≤ 1% | `RenderFrameRate` 采样 30 次 × 3 档 |
| 展开总时长 | 5 张 ≤ 320 ms，8 张 ≤ 420 ms | `Stopwatch` 打点日志 |
| 一到底 | 展开态 `_viewport.HiddenBelow == 0` 且 `Count == MemberCount` | 诊断断言 |
| 单张拖出 | 3 / 8 张逐张拖出全部成功，文件名规则正确 | 桌面文件核对 |
| 组自动解散 | 剩 1 张自动 `Unstack`，`IsGroupAlive == false` | 日志 + 断言 |
| 批量落盘 | 3 / 8 / 30 张零弹窗落盘，文件数一致 | 文件夹核对 |
| 批量发送 | 8 张一次性进入微信输入框 | 实际发送截图 |
| 手势不互斥 | 单击 / 双击 / 拖出 / 拖组 / 拖绳 连续 20 轮零误判 | 手工测试表 |
| 无输入丢失 | 收起 120 ms 窗口内连点 5 次全部命中 | 手工 + 日志 |

---

## 七、风险与缓解

| 风险 | 触发场景 | 缓解措施 |
|---|---|---|
| 鼠标捕获被抢导致拖拽中断 | 条子是 `WS_EX_NOACTIVATE` 分层窗口，焦点不在本进程 | 拖放一律走 OLE `DoDragDrop` + `FileDrop`，绝不依赖 `CaptureMouse`；单击判定零捕获（v1.2.5 已修正，作为硬约束写进代码注释） |
| 展开动画与绳带重排抢同一帧 | `LayoutExpanded()` 改尺寸触发外层重排 | 动画只改 `TranslateTransform.Y`；目标尺寸在动画前一次性 `Measure/Arrange`；展开期冻结组外摆动 |
| 手势冲突：拖绳 vs 拖组 vs 拖单张 | 牌面正好压在绳带区 | 保留 `IsInsideStack(e.OriginalSource)` 豁免（`LineWindow.xaml.cs:1436`）；单张拖出阈值 24 px < 组拖出 40 px，且成员仅在 `Expanded` 态可命中，互斥且可区分 |
| 展开态全量铺开超出屏幕 | 8 张以上组高超过绳带可视区 | 组高允许溢出自带滚动（复用 `OnShelfMouseWheel`），并给展开态独立的 `ExpandViewport.Offset` 复位，避免滚动位置污染下一组 |
| `Collapsing` 吞输入造成连点丢失 | 用户快速开合 | 状态回落改由动画 `Completed` 驱动，删除 120 ms 定时器吞输入窗口 |
| 多文件 OLE 数据对象过大 | 30 张以上整组拖出 | 上限 30 张并提示"已取前 30 张"；临时文件 5 min 清理 |
| 目标应用不接 `FileDrop` | 某些 IM 只收 `Bitmap` | `DataObject` 同时挂 `FileDrop` + `Bitmap`（单张场景），批量场景回退提示改用"全部另存为" |
| 性能回退：摆动 ticker 叠加 | 多组同时在屏 | 组摆动与单张共用 `LineWindow` 单一 ticker；`settled` 后立即从 ticker 摘除 |
| 视觉回归：组摆动与阴影不同步 | 组旋转后阴影仍按静止算 | 复用 `UpdateShadowFromSway`，归一化分母换成组 `MaxSwayAngle`，随角度同帧更新 |

---

## 八、实施顺序

1. **S1（P0）** 抽出 `SwayHost`，`StackPeg` 接入组摆动（可独立验收、无交互改动）。
2. **S2（P0）** 展开动画重写：尺寸一次性定、只动 `TranslateTransform`、取消窗口化裁剪、`Collapsing` 改 `Completed` 驱动。
3. **S3（P1）** 展开态成员命中恢复 + 单击预览 / 双击编辑 + 单张 `DoDragDrop` + 组自动补齐 / 解散。
4. **S4（P1）** `BuildGroupDataObject` + `SaveAllTo` + `SendAll`，落点语义分流、临时文件生命周期。
5. **S5** 回归：把上述量化项做成 `Sillshot.exe --diag-stack` 的新检查段（现有 26 项自检扩展），保证每次发布前一键复核。

S1 / S2 无交互依赖可并行；S3 必须在 S2 后（依赖展开态尺寸稳定）；S4 复用 S3 的取件接口。每阶段交付前跑发布版 `--diag-stack` 全绿再覆盖桌面目录。
