using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Sillshot.Capture;
using Sillshot.Core;
using Sillshot.Line;

namespace Sillshot.Diagnostics;

/// <summary>
/// 叠放组命中/布局自检（v1.2.5）。用途：不依赖人手点击，直接回答三个问题——
///   1. StackPeg 进 Canvas 后到底有没有被布局（ActualWidth/Height 是否非零）；
///   2. 牌面中心的命中目标是不是 StackPeg（不是的话命中层就是空的）；
///   3. Expand/Collapse 是否真的改变了状态与尺寸。
/// 命中测试用 VisualTreeHelper.HitTest —— 与 WPF 派发鼠标事件走的是同一套判定，
/// 所以"命中返回 StackPeg"等价于"点击能到达它"。
/// 运行：Sillshot.exe --diag-stack，结果写日志并打印到控制台。
/// </summary>
internal static class StackDiag
{
    public static int Run()
    {
        // 重定向到文件时 Console 默认走系统 ANSI 代码页（简中 = GBK），中文会变乱码，
        // 贴进报告里完全没法看。显式切 UTF-8；没有控制台时（纯 GUI 进程）会抛，忽略即可。
        try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { /* 无控制台 */ }

        var failures = 0;

        void Check(string name, bool ok, string detail)
        {
            if (!ok) failures++;
            var line = $"{(ok ? "PASS" : "FAIL")}  {name}  {detail}";
            Log.Info("[diag-stack] " + line);
            Console.WriteLine(line);
        }

        // 环境不可控（用户正在动鼠标、窗口被抢占）时用 SKIP：如实记账但不判失败。
        void Skip(string name, string why, string detail)
        {
            var line = $"SKIP  {name}  {why}  {detail}";
            Log.Info("[diag-stack] " + line);
            Console.WriteLine(line);
        }

        // ---- 造三条合成截图 ----
        var store = new ShotStore(100, TimeSpan.Zero, long.MaxValue, new SystemClock());
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var shot = store.Add(MakeImage(320 + i * 40, 200));
            ids.Add(shot.Id);
        }

        // ---- 叠放 ----
        var gid = store.Stack(ids);
        Check("Stack 建组", gid is not null, $"groupId={gid}");

        // ---- 装进 Canvas（结构与 LineWindow 的 Stage 一致）----
        var canvas = new Canvas { Width = 1536, Height = 400, ClipToBounds = true };
        var stack = new StackPeg(store, ids, PegOptions.Default) { GroupId = gid!.Value };
        stack.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        stack.Arrange(new Rect(0, 0, stack.Width, stack.Height));
        Canvas.SetLeft(stack, 100);
        Canvas.SetTop(stack, 30);
        canvas.Children.Add(stack);

        var host = new Window
        {
            Width = 1536,
            Height = 400,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            Left = -4000,
            Top = -4000,
            Content = canvas,
        };
        host.Show();
        host.UpdateLayout();

        Check("布局尺寸", stack.ActualWidth > 0 && stack.ActualHeight > 0,
            $"actual={stack.ActualWidth:0.#}x{stack.ActualHeight:0.#} declared={stack.Width:0.#}x{stack.Height:0.#}");

        // ---- 牌面中心命中测试 ----
        var cx = Canvas.GetLeft(stack) + stack.ActualWidth / 2;
        var cy = Canvas.GetTop(stack) + stack.ActualHeight / 2;
        var hit = VisualTreeHelper.HitTest(host, new Point(cx, cy));
        var hitIsStack = IsSelfOrDescendant(hit?.VisualHit, stack);
        Check("牌面中心可命中", hitIsStack,
            $"point=({cx:0.#},{cy:0.#}) hit={Describe(hit?.VisualHit)}");

        // ---- 边缘命中（右下层露出的那一条）----
        var ex = Canvas.GetLeft(stack) + stack.ActualWidth - 3;
        var ey = Canvas.GetTop(stack) + stack.ActualHeight - 3;
        var hitEdge = VisualTreeHelper.HitTest(host, new Point(ex, ey));
        Check("牌面边缘可命中", IsSelfOrDescendant(hitEdge?.VisualHit, stack),
            $"point=({ex:0.#},{ey:0.#}) hit={Describe(hitEdge?.VisualHit)}");

        // ---- v1.2.6：组摆动继承（收起态才摆；展开态应衰减到 0）----
        stack.PlayDrop();
        var dropAngle = stack.SwayAngle;
        var excited = !stack.IsSettled;
        var movedByStep = false;
        for (var i = 0; i < 5; i++)
        {
            stack.StepSway(1.0 / 60.0);
            if (Math.Abs(stack.SwayAngle - dropAngle) > 0.05) movedByStep = true;
        }
        Check("组摆动·起手与积分", excited && Math.Abs(dropAngle) > 5 && movedByStep,
            $"drop={dropAngle:0.##}° settled={stack.IsSettled} 走了={movedByStep}");

        var swaySettled = false;
        for (var i = 0; i < 3000; i++)
        {
            if (!stack.StepSway(1.0 / 60.0)) continue;
            swaySettled = true;
            break;
        }
        Check("组摆动·会停稳", swaySettled && Math.Abs(stack.SwayAngle) < 0.05,
            $"angle={stack.SwayAngle:0.###}° settled={stack.IsSettled}");
        stack.FreezeSway();

        // ---- 展开 ----
        var beforeH = stack.Height;
        stack.Expand();
        host.UpdateLayout();
        Check("展开状态", stack.IsExpanded, $"state={stack.State}");
        Check("展开增高", stack.Height > beforeH, $"{beforeH:0.#} -> {stack.Height:0.#}");
        Check("展开成员可见", CountVisible(stack) >= 3, $"visible={CountVisible(stack)}");
        Check("展开一到底(3 张无隐藏)", stack.HiddenBelow == 0,
            $"visibleCount={stack.ExpandVisibleCount} hidden={stack.HiddenBelow}");

        // v1.2.6：展开态成员恢复命中 —— 单张拖出/双击编辑全靠这一步。
        // 取纵向最下面那行（它不在组自身的命中层上，最容易验证是否真的落到 PegView）。
        var memPegs = LogicalChildren(stack).OfType<PegView>()
            .Where(p => p.Visibility == Visibility.Visible)
            .OrderBy(p => p.Margin.Top)
            .ToList();
        if (memPegs.Count > 0)
        {
            var bottom = memPegs[^1];
            var bp = bottom.TranslatePoint(
                new Point(bottom.ActualWidth / 2, bottom.ActualHeight / 2), host);
            var bh = VisualTreeHelper.HitTest(host, bp);
            Check("展开态单张可命中", IsSelfOrDescendant(bh?.VisualHit, bottom),
                $"row={(memPegs.Count - 1)} pt=({bp.X:0.#},{bp.Y:0.#}) hit={Describe(bh?.VisualHit)}");
        }
        else
        {
            Check("展开态单张可命中", false, "视觉树里没有可见 PegView");
        }

        var hit2 = VisualTreeHelper.HitTest(host, new Point(cx, cy));
        Check("展开后仍可命中", IsSelfOrDescendant(hit2?.VisualHit, stack), $"hit={Describe(hit2?.VisualHit)}");

        // ---- 展开态逐成员自指（v1.2.6 P1-1 前置）----
        // 用户报的"组内只有第一张能被双击预览"，根因只可能出在两条之一：
        //   ① 命中链上别的成员/组把这一击抢走了（点到第 3 张，事件却落在第 1 张上）；
        //   ② TryResolveShot 解析出的不是自己的 shot（绑定错位）。
        // 两条一起验，逐成员过一遍，而不是只测最下面那一行。
        var selfHit = 0;
        var selfResolve = 0;
        var resolveBad = new List<string>();
        foreach (var member in memPegs)
        {
            var mp = member.TranslatePoint(
                new Point(member.ActualWidth / 2, member.ActualHeight / 2), host);
            var mh = VisualTreeHelper.HitTest(host, mp);
            if (IsSelfOrDescendant(mh?.VisualHit, member)) selfHit++;

            if (member.TryResolveShotForDiag(out var ms) && ms.Id == member.ShotIdForDiag)
            {
                selfResolve++;
            }
            else
            {
                var want = member.ShotIdForDiag.ToString()[..6];
                var got = ms is null ? "null" : ms.Id.ToString()[..6];
                resolveBad.Add($"{want}→{got}");
            }
        }
        Check("展开态·点哪张是哪张", memPegs.Count >= 3 && selfHit == memPegs.Count,
            $"selfHit={selfHit}/{memPegs.Count}");
        Check("展开态·每张解析到自己", memPegs.Count >= 3 && selfResolve == memPegs.Count,
            $"selfResolve={selfResolve}/{memPegs.Count}" +
            (resolveBad.Count > 0 ? " 错位=" + string.Join(",", resolveBad) : ""));

        // ---- 滚轮纵向预览（3 张 < 上限 4，不该动，应该冒泡）----
        Check("预览到底冒泡", !stack.TurnExpandWheel(-1), $"offset={stack.ExpandOffset} hidden={stack.HiddenBelow}");

        // ---- 收起 ----
        stack.Collapse(instant: true);
        host.UpdateLayout();
        Check("收起状态", stack.State == StackPeg.StackState.Collapsed, $"state={stack.State}");
        Check("收起高度还原", Math.Abs(stack.Height - beforeH) < 0.6, $"{stack.Height:0.#} vs {beforeH:0.#}");

        // ---- 单击处理链：走组自己的 OnMouseLeftButtonDown/Up（不注入 OS 输入，
        //      也不泵消息循环，免得真实鼠标事件插进来把捕获抢走）----
        var handlerDown = RaiseButton(stack, down: true);
        var pressHeld = ReadField(stack, "_pressed");
        var capHeld = ReadField(stack, "_hasCapture");
        var pressAt = ReadField(stack, "_pressAt");
        var stateAfterDown = stack.State;
        RaiseButton(stack, down: false);
        host.UpdateLayout();
        Check("单击处理链·展开", handlerDown && stack.IsExpanded,
            $"state={stack.State} h={stack.Height:0.#} handler={(handlerDown ? "找到" : "缺失")} " +
            $"按下后 _pressed={pressHeld} _hasCapture={capHeld} _pressAt={pressAt} state={stateAfterDown}");

        // 恢复收起态，后面的类型隔离/拆开用例按收起态走
        stack.Collapse(instant: true);
        host.UpdateLayout();

        // ---- 类型隔离 ----
        var mixed = new List<Guid> { ids[0] };
        mixed.Add(store.AddText("一段文字").Id);
        var threw = false;
        try { store.Stack(mixed); }
        catch (ArgumentException) { threw = true; }
        Check("图片与文字不可混叠", threw, threw ? "已拒绝" : "未拒绝");

        // ---- 拆开 ----
        var n = store.Unstack(gid.Value);
        Check("拆开叠放", n == 3 && !store.IsGroupAlive(gid.Value), $"members={n}");

        // ---- 摘成员（v1.2.6：展开态单张被拖出后的补齐/解散语义）----
        // 判定依据：摘一张后组仍有效且组序从 0 重排；再摘一张剩 1 张时组自动解散，
        // 不留"单张假组"（否则绳上会出现一个没有组的叠放位）。
        var gid2 = store.Stack(ids);
        if (gid2 is { } g2)
        {
            var keepAlive = store.DetachMember(g2, ids[1]);
            var rest = store.GetGroup(g2);
            Check("摘成员·组仍有效", keepAlive && rest.Count == 2,
                $"alive={keepAlive} rest={rest.Count}");
            Check("摘成员·组序重排", rest.Count == 2 && rest[0].GroupOrder == 0 && rest[1].GroupOrder == 1,
                $"orders={(rest.Count == 2 ? $"{rest[0].GroupOrder},{rest[1].GroupOrder}" : "n/a")}");
            var alive2 = rest.Count == 2 && store.DetachMember(g2, rest[0].Id);
            Check("摘成员·剩一张自动解散", !alive2 && !store.IsGroupAlive(g2),
                $"alive={alive2} count={store.GetGroup(g2).Count}");
        }
        else
        {
            Check("摘成员·建组", false, "重新建组失败");
        }

        // v1.2.6 P2-1：拖入成组会先摘旧组再新建组，同一个 id 有可能被传两次。
        // Stack 必须自己挡掉重复，否则会造出一个"只有 1 个真实成员"的坏组，
        // 之后 DetachMember 的 ≥2 判定、徽标张数、展开列表全部跟着失真。
        var dupIds = store.Shots.Where(s => s.Kind == ShotKind.Image).Select(s => s.Id).Take(2).ToList();
        if (dupIds.Count == 2)
        {
            var dupGid = store.Stack(new[] { dupIds[0], dupIds[0] });
            var dupCount = dupGid is null ? 0 : store.GetGroup(dupGid.Value).Count;
            Check("成组·重复 id 不造单成员组", dupGid is null || dupCount >= 2, $"gid={dupGid} count={dupCount}");
            if (dupGid is not null) store.Unstack(dupGid.Value);
        }
        else
        {
            Check("成组·重复 id 不造单成员组", false, $"图片不足 2 张（{dupIds.Count}）");
        }

        host.Close();

        // ---- 滚动惯性公式（v1.2.6 P0-4）：纯数值，不依赖窗口 ----
        // 倾角：300 DIP/s → 5.4°，1000 DIP/s 被钳到 6°；方向必须跟速度同号。
        var tiltSlow = LineWindow.ScrollTiltFor(300);
        var tiltFast = LineWindow.ScrollTiltFor(1000);
        var tiltNeg = LineWindow.ScrollTiltFor(-300);
        Check("滚动倾角·线性与钳位",
            Math.Abs(tiltSlow - 5.4) < 1e-6 && Math.Abs(tiltFast - 6.0) < 1e-9 && Math.Abs(tiltNeg + 5.4) < 1e-6,
            $"300→{tiltSlow:0.###} 1000→{tiltFast:0.###} -300→{tiltNeg:0.###}");

        // 橡皮筋：单调递增、有界于 d、且单次推力下被明显压缩（不许 1:1 跟手滑出去）。
        var dScale = 376.0;
        var rubber0 = LineWindow.RubberVisible(0, dScale);
        var rubber1 = LineWindow.RubberVisible(44, dScale);
        var rubber2 = LineWindow.RubberVisible(160, dScale);
        var rubberHuge = LineWindow.RubberVisible(1e6, dScale);
        Check("橡皮筋·单调且有界",
            rubber0 == 0 && rubber1 > rubber0 && rubber2 > rubber1 && rubberHuge < dScale && rubber2 < 160,
            $"0→{rubber0:0.#} 44→{rubber1:0.#} 160→{rubber2:0.#} 1e6→{rubberHuge:0.#} 上限={dScale:0.#}");

        // ================= 第二阶段：真实 LineWindow 的 OS 层命中 =================
        // 第一阶段的隔离 Canvas 证明"StackPeg 本身可命中"，但条子是**分层窗口**，
        // 系统按逐像素 alpha 决定这一击归谁；透明像素直接穿到下层的窗口。
        // 所以真正要问的是：牌面那一点的 WindowFromPoint 是不是我们的 HWND。
        RunRealWindowChecks(Check, Skip);

        var summary = $"结果：{(failures == 0 ? "全部通过" : $"{failures} 项失败")}";
        Log.Info("[diag-stack] " + summary);
        Console.WriteLine(summary);
        return failures == 0 ? 0 : 1;
    }

    /// <summary>第二阶段：造一条真实条子，Show 出来，用 WindowFromPoint 验证点击归属。</summary>
    private static void RunRealWindowChecks(Action<string, bool, string> check, Action<string, string, string> skip)
    {
        LineWindow? line = null;
        ShotStore? store = null;
        try
        {
            // 用主屏真实尺寸，避免窗口被摆到屏幕外导致 PointToScreen 失去意义。
            var w = GetSystemMetrics(0);
            var h = GetSystemMetrics(1);
            var geo = new ScreenGeometry(0, 0, w, h, 1.0);

            store = new ShotStore(100, TimeSpan.Zero, long.MaxValue, new SystemClock());
            var ids = new List<Guid>();
            for (var i = 0; i < 3; i++) ids.Add(store.Add(MakeImage(300, 180)).Id);
            var gid = store.Stack(ids);
            check("真实窗口·建组", gid is not null, $"groupId={gid}");

            line = new LineWindow(geo, store, PegOptions.Default) { AllowTempFiles = false };
            line.Show();
            Pump(120);
            line.SlideIn();
            Pump(700);   // 等滑动弹簧落位（≈220 DIP，Damping 16）

            var stack = FindStack(line);
            check("真实窗口·组在位", stack is not null,
                stack is null ? "Stage 里找不到 StackPeg" : $"actual={stack.ActualWidth:0.#}x{stack.ActualHeight:0.#}");

            if (stack is not null)
            {
                var left = Canvas.GetLeft(stack);
                var top = Canvas.GetTop(stack);
                check("真实窗口·挂载坐标有效", !double.IsNaN(left) && !double.IsNaN(top) && left > 0 && top >= 0,
                    $"left={left:0.#} top={top:0.#} stage={line.ActualWidth:0.#}x{line.ActualHeight:0.#}");

                // 牌面中心：物理屏幕坐标 → 问系统这一击归谁
                var center = new Point(stack.ActualWidth / 2, stack.ActualHeight / 2);
                var phys = stack.PointToScreen(center);
                var owner = RootOf((int)phys.X, (int)phys.Y);
                var self = new WindowInteropHelper(line).Handle;
                check("真实窗口·牌面中心归本窗口", owner == self,
                    $"pt=({phys.X:0},{phys.Y:0}) owner=0x{owner.ToInt64():X} self=0x{self.ToInt64():X}");

                // WPF 层命中（与系统层对照：两者都过才算真的能点）
                var local = stack.TranslatePoint(center, line);
                var wpfHit = line.InputHitTest(local) as DependencyObject;
                check("真实窗口·WPF 命中到组", IsSelfOrDescendant(wpfHit, stack), $"hit={Describe(wpfHit)}");

                // 负对照：条子下方的空白区应当是透明的 → 这一击不属于本窗口（穿透到桌面）。
                // 反过来证明"牌面中心归本窗口"不是窗口整体在吃鼠标的假阳性。
                var blank = new Point(line.ActualWidth / 2, 500);
                var blankPhys = line.PointToScreen(blank);
                check("真实窗口·空白处穿透", RootOf((int)blankPhys.X, (int)blankPhys.Y) != self,
                    $"pt=({blankPhys.X:0},{blankPhys.Y:0})");

                // ================= 第三阶段：真点一下（SendInput） =================
                // 前两项只证明"坐标能到本窗口"，这一项证明"点击真的走完 into Expand"，
                // 覆盖 OS → 分层窗口 → Root 预览事件 → StackPeg 的整条输入链。
                // 同时挂两个计数器，用来把失败点钉死在"OS 没派发"还是"派发了但组没收到"。
                var winDown = 0;
                var stackDown = 0;
                void CountWin(object? _, System.Windows.Input.MouseButtonEventArgs __) => winDown++;
                void CountStack(object? _, System.Windows.Input.MouseButtonEventArgs __) => stackDown++;
                line.PreviewMouseLeftButtonDown += CountWin;
                stack.PreviewMouseLeftButtonDown += CountStack;

                // 先确认"牌面真的画在屏幕上了"：分层窗口若内容没合成出来，
                // 像素 alpha=0，OS 会把点击派发到下层窗口，我们永远收不到。
                var origin = line.PointToScreen(new Point(0, 0));
                check("窗口原点在屏顶", Math.Abs(origin.Y) < 4, $"origin=({origin.X:0},{origin.Y:0})");
                var cap = ScreenCapture.CaptureRegion((int)phys.X - 2, (int)phys.Y - 2, 4, 4);
                var px = PixelAt(cap, 2, 2);
                check("牌面像素已合成", IsPanelColor(px), $"rgb=({px.R},{px.G},{px.B}) 期望≈(224,144,64)");

                GetCursorPos(out var saved);
                try
                {
                    if (!line.IsOpen) { line.SlideIn(); Pump(600); }

                    SetCursorPos((int)phys.X, (int)phys.Y);
                    Pump(120);
                    GetCursorPos(out var nowCursor);
                    var landed = Math.Abs(nowCursor.X - phys.X) <= 2 && Math.Abs(nowCursor.Y - phys.Y) <= 2;

                    // 有人在用鼠标时 SetCursorPos 会被真实输入立刻覆盖，
                    // 注入的点击也就不可能落在这张牌上。这时只报告 SKIP，不算失败，
                    // 免得把"用户在动鼠标"误判成"功能坏了"。
                    if (!landed)
                    {
                        skip("点击链路", "光标被真实输入抢走，无法注入点击",
                            $"cursor=({nowCursor.X},{nowCursor.Y}) want=({phys.X:0},{phys.Y:0})");
                    }
                    else
                    {
                        LeftClick();
                        Pump(500);
                        check("点击1·到达窗口", winDown > 0, $"windowDown={winDown} stackDown={stackDown}");
                        check("点击1·到达组", stackDown > 0, $"stackDown={stackDown}");
                        check("点击1·展开", stack.IsExpanded, $"state={stack.State} h={stack.ActualHeight:0.#}");

                        // 注入被环境吞掉时，改用 PostMessage 直接把点击投进窗口，
                        // 验证"应用侧从 Root 预览到 StackPeg"这段逻辑本身是通的。
                        if (!stack.IsExpanded)
                        {
                            winDown = 0;
                            stackDown = 0;
                            PostClick(self, (int)phys.X, (int)phys.Y);
                            Pump(400);
                            check("投递点击·到达组", stackDown > 0, $"stackDown={stackDown}");
                            check("投递点击·展开", stack.IsExpanded, $"state={stack.State}");
                        }

                        if (stack.IsExpanded)
                        {
                            // v1.2.6：收起入口是盖在夹子区上的透明命中层（_collapseStrip，高 FrameTop+2），
                            // 所以要打在夹子中线，而不是 FrameTop+12（那里已经是成员牌面）。
                            var topPt = stack.PointToScreen(new Point(stack.ActualWidth / 2, PegView.FrameTop / 2.0));
                            winDown = 0;
                            stackDown = 0;
                            SetCursorPos((int)topPt.X, (int)topPt.Y);
                            Pump(120);
                            GetCursorPos(out var c2);
                            if (Math.Abs(c2.Y - topPt.Y) <= 2)
                            {
                                LeftClick();
                                Pump(600);
                                check("点击顶卡·到达组", stackDown > 0, $"stackDown={stackDown}");
                                check("点击顶卡·收起", stack.State == StackPeg.StackState.Collapsed, $"state={stack.State}");
                            }
                        }
                    }

                    // 兜底：注入输入被真实鼠标抢占时，直接在 WPF 层把"按下/松开"递给组，
                    // 走它自己的 OnMouseLeftButtonDown/Up 与 Root 的预览过滤。
                    // OS 派发那一段已由上面三项独立证明，这里补的是最后一段处理链。
                    var synthetic = false;
                    if (stack.State == StackPeg.StackState.Collapsed)
                    {
                        synthetic = true;
                        var lost = new List<string>();
                        void OnLost(object? _, MouseEventArgs __) => lost.Add(ShortTrace(1, 6));
                        stack.LostMouseCapture += OnLost;
                        var downOk = RaiseButton(stack, down: true);
                        // 读 _pressed 必须与按下同一拍：中间一旦 Pump，真实鼠标移动会按物理按键
                        // 状态把按下态作废（那是真机上的正确行为，但会让断言读到 False）。
                        var pressed = ReadField(stack, "_pressed");
                        RaiseButton(stack, down: false);
                        Pump(600);
                        stack.LostMouseCapture -= OnLost;
                        var detail =
                            $"state={stack.State} h={stack.ActualHeight:0.#} handler={(downOk ? "找到" : "缺失")} " +
                            $"按下后 _pressed={pressed} 成员={stack.MemberCount} " +
                            $"丢捕获={lost.Count}次[{string.Join(" | ", lost)}]";
                        if (stack.IsExpanded || lost.Count == 0)
                            check("合成事件·展开", stack.IsExpanded, detail);
                        else
                            // 按下与松开之间被真实鼠标事件打断（InputManager 重派捕获），
                            // 这一次按键在物理上就不连续，不能据此判定组件逻辑。
                            skip("合成事件·展开", "按下过程中真实鼠标输入抢走捕获，按键不连续", detail);
                    }
                    if (synthetic && stack.IsExpanded)
                    {
                        // 收起：展开态点第一张才会收起，而行号由真实光标位置算出，
                        // 光标不在我们手里时不能靠点击，直接调收起再看动画是否落到位。
                        stack.Collapse();
                        Pump(700);
                        check("合成事件·收起还原", stack.State == StackPeg.StackState.Collapsed,
                            $"state={stack.State} h={stack.ActualHeight:0.#}");
                    }
                }
                finally
                {
                    line.PreviewMouseLeftButtonDown -= CountWin;
                    stack.PreviewMouseLeftButtonDown -= CountStack;
                    SetCursorPos(saved.X, saved.Y);   // 光标还给用户原位
                }
            }
        }
        catch (Exception ex)
        {
            check("真实窗口阶段异常", false, ex.GetType().Name + ": " + ex.Message);
            Log.Error("[diag-stack] 真实窗口阶段异常", ex);
        }
        finally
        {
            try { line?.Close(); } catch { /* 关窗失败不影响判定 */ }
            // ShotStore 没有 Dispose/Clear：诊断进程随即退出，交给 GC 即可。
        }
    }

    /// <summary>读 32bpp 位图的一个像素（越界返回黑色）。</summary>
    private static (byte R, byte G, byte B) PixelAt(System.Windows.Media.Imaging.BitmapSource bmp, int x, int y)
    {
        if (x < 0 || y < 0 || x >= bmp.PixelWidth || y >= bmp.PixelHeight) return (0, 0, 0);
        var px = new byte[4];
        bmp.CopyPixels(new Int32Rect(x, y, 1, 1), px, 4, 0);
        return (px[2], px[1], px[0]);   // Bgra32 → R,G,B
    }

    /// <summary>合成测试图是 B=0x40 G=0x90 R=0xE0 的橙蓝块，容差判定即可。</summary>
    private static bool IsPanelColor((byte R, byte G, byte B) p) =>
        Math.Abs(p.R - 0xE0) < 40 && Math.Abs(p.G - 0x90) < 40 && Math.Abs(p.B - 0x40) < 40;

    /// <summary>
    /// 把一次左键按下+抬起直接投递给窗口（物理屏幕坐标 → 客户区坐标）。
    /// 用来绕过注入输入被环境吞掉的情况，单纯验证 WPF 输入管线。
    /// </summary>
    private static void PostClick(IntPtr hwnd, int screenX, int screenY)
    {
        GetWindowRect(hwnd, out var r);
        var cx = screenX - r.Left;
        var cy = screenY - r.Top;
        var lp = (IntPtr)((cy << 16) | (cx & 0xFFFF));
        PostMessage(hwnd, 0x0201, (IntPtr)1, lp);   // WM_LBUTTONDOWN
        PostMessage(hwnd, 0x0200, IntPtr.Zero, lp); // WM_MOUSEMOVE
        PostMessage(hwnd, 0x0202, IntPtr.Zero, lp); // WM_LBUTTONUP
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DIAGRECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out DIAGRECT rect);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    /// <summary>
    /// 直接调组的鼠标按下/松开处理函数。WPF 的 MouseLeftButtonDown/Up 是 Direct 事件，
    /// 由输入系统从 MouseDown/MouseUp 转出来，手动 RaiseEvent 不会被当成一次真实按键；
    /// 这里跳过事件管线，只验证"处理器本身的判定逻辑"。
    /// OS 侧派发已由 WindowFromPoint + InputHitTest 两项独立证明。
    /// </summary>
    private static bool RaiseButton(UIElement target, bool down) => InvokeButtonHandler(target, down);

    private static bool InvokeButtonHandler(UIElement target, bool down)
    {
        var name = down ? "OnMouseLeftButtonDown" : "OnMouseLeftButtonUp";
        var method = target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
        if (method is null) return false;

        var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        {
            RoutedEvent = down ? UIElement.MouseLeftButtonDownEvent : UIElement.MouseLeftButtonUpEvent,
            Source = target,
        };
        method.Invoke(target, new object[] { args });
        return true;
    }

    /// <summary>读私有字段，用于把失败点钉在"处理器没跑"还是"状态被别处清掉"。</summary>
    private static object? ReadField(object target, string name)
    {
        var f = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        return f?.GetValue(target);
    }

    /// <summary>短调用栈：谁把鼠标捕获抢走了。</summary>
    private static string ShortTrace(int skip, int take)
    {
        var st = new StackTrace(skip, false);
        return string.Join(" <- ", st.GetFrames()!
            .Take(take)
            .Select(f => $"{f.GetMethod()?.DeclaringType?.Name}.{f.GetMethod()?.Name}"));
    }

    /// <summary>沿视觉树找第一个 StackPeg。</summary>
    private static StackPeg? FindStack(DependencyObject root)
    {
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur is StackPeg s) return s;
            var n = VisualTreeHelper.GetChildrenCount(cur);
            for (var i = 0; i < n; i++) queue.Enqueue(VisualTreeHelper.GetChild(cur, i));
        }
        return null;
    }

    /// <summary>往指定物理坐标派一次命中查询，返回根窗口 HWND。</summary>
    private static IntPtr RootOf(int x, int y) => GetAncestor(WindowFromPoint(new DIAGPOINT(x, y)), 2);

    /// <summary>跑消息循环 ms 毫秒（让 DispatcherTimer 与布局真正推进）。</summary>
    private static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(ms),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DIAGPOINT
    {
        public int X;
        public int Y;
        public DIAGPOINT(int x, int y) { X = x; Y = y; }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(DIAGPOINT pt);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out DIAGPOINT pt);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    /// <summary>一次完整的左键按下+抬起（不移动光标，位置由 SetCursorPos 先摆好）。</summary>
    private static void LeftClick()
    {
        const uint LEFTDOWN = 0x0002, LEFTUP = 0x0004;
        mouse_event(LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
        Sleep(30);
        mouse_event(LEFTUP, 0, 0, 0, UIntPtr.Zero);
    }

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extra);

    [DllImport("kernel32.dll")]
    private static extern void Sleep(uint ms);

    private static BitmapSource MakeImage(int w, int h)
    {
        var stride = w * 4;
        var pixels = new byte[stride * h];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i + 0] = 0x40;   // B
            pixels[i + 1] = 0x90;   // G
            pixels[i + 2] = 0xE0;   // R
            pixels[i + 3] = 0xFF;   // A（必须不透明，否则分层窗口里点不到）
        }
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bmp.Freeze();
        return bmp;
    }

    private static int CountVisible(StackPeg stack)
    {
        var n = 0;
        foreach (var child in LogicalChildren(stack))
            if (child is PegView { Visibility: Visibility.Visible }) n++;
        return n;
    }

    private static IEnumerable<object> LogicalChildren(StackPeg stack)
    {
        // StackPeg 的内容是 private 的 Grid；沿视觉树捞出成员即可。
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(stack);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            var count = VisualTreeHelper.GetChildrenCount(cur);
            for (var i = 0; i < count; i++)
            {
                var c = VisualTreeHelper.GetChild(cur, i);
                yield return c;
                queue.Enqueue(c);
            }
        }
    }

    private static bool IsSelfOrDescendant(DependencyObject? node, DependencyObject root)
    {
        while (node is not null)
        {
            if (ReferenceEquals(node, root)) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    private static string Describe(DependencyObject? d) => d switch
    {
        null => "(空)",
        StackPeg => "StackPeg",
        PegView => "PegView",
        Border b => $"Border(bg={b.Background})",
        Canvas => "Canvas",
        Window => "Window",
        _ => d.GetType().Name,
    };
}
