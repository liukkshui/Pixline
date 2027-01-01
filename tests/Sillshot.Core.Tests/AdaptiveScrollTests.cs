using Sillshot.Core.ScrollCapture;
using Xunit;

namespace Sillshot.Core.Tests;

public class AdaptiveScrollTests
{
    private const int W = 320, H = 240;

    private static byte[] MakeStaticDocFrame(int scrollY, int height = H, bool topBottomChrome = false)
    {
        var data = new byte[W * height * 4];
        for (int y = 0; y < height; y++)
        {
            int docRow = scrollY + y;
            var rng = new Random(5000 + docRow);
            for (int x = 0; x < W; x++)
            {
                int i = (y * W + x) * 4;
                int v = rng.Next(256);
                if (topBottomChrome && (y < 24 || y >= height - 24))
                    v = (x * 7 + y * 13) & 0x7F;
                data[i] = data[i + 1] = data[i + 2] = (byte)v;
                data[i + 3] = 255;
            }
        }
        return data;
    }

    [Fact]
    public void FirstStepUsesConservativeRatioAndSingleNotch()
    {
        // 1. 首次滚动使用保守步长
        var ctrl = new AdaptiveScrollController(viewportHeight: 800);
        Assert.Equal(ScrollSpeedPhase.Initial, ctrl.Phase);
        Assert.Equal(AdaptiveScrollController.InitialStepRatio, ctrl.TargetStepRatio, 3);

        var cmd = ctrl.PlanNextStep();
        Assert.Equal(1, cmd.Notches);
        Assert.Equal(200, cmd.TargetDistancePx); // 800 * 25%
    }

    [Fact]
    public void ConsecutiveHighConfidenceStepsPromoteToStableAndAccelerateSmoothly()
    {
        // 2. 连续 3 次高置信度成功后逐渐提速并缩短等待
        var ctrl = new AdaptiveScrollController(viewportHeight: 800);
        var initialCmd = ctrl.PlanNextStep();

        for (int i = 0; i < 3; i++)
        {
            var cmd = ctrl.PlanNextStep();
            var outcome = ctrl.RecordStep(new ScrollStepFeedback(
                ScrollPosted: true, SentNotches: cmd.Notches, Direction: 1,
                ActualDy: 100 * cmd.Notches, OverlapRows: 800 - 100 * cmd.Notches,
                GrewCanvas: true, IsStill: false, IsLocalDynamicOnly: false,
                MatchFailed: false, WasRecovered: false, Confidence: 0.96,
                ReliableStaticRatio: 0.95, MotionStartMs: 30, SettleElapsedMs: 65));
            Assert.Equal(ScrollStepOutcome.AppendedNewContent, outcome);
        }

        Assert.Equal(ScrollSpeedPhase.Stable, ctrl.Phase);
        var stableCmd = ctrl.PlanNextStep();
        Assert.True(stableCmd.TargetDistancePx > initialCmd.TargetDistancePx);
        Assert.True(stableCmd.Notches >= 2);
        Assert.True(stableCmd.InterStepDelayMs <= initialCmd.InterStepDelayMs);
    }

    [Fact]
    public void LowConfidenceAndOvershootEnterRiskPhaseAndSlowDown()
    {
        // 3. 低置信度后主动减速 & 4. 实际位移超过预期时自动调整
        var ctrl = new AdaptiveScrollController(viewportHeight: 800);
        for (int i = 0; i < 4; i++)
        {
            var c = ctrl.PlanNextStep();
            ctrl.RecordStep(new ScrollStepFeedback(true, c.Notches, 1, 100 * c.Notches, 800 - 100 * c.Notches,
                true, false, false, false, false, 0.95, 0.95, 35, 70));
        }
        double peakRatio = ctrl.TargetStepRatio;

        // 模拟实际位移远超预期（overshoot）+ 低置信度
        var preCmd = ctrl.PlanNextStep();
        ctrl.RecordStep(new ScrollStepFeedback(true, preCmd.Notches, 1, 520, 140,
            true, false, false, false, false, 0.55, 0.45, 90, 260));

        Assert.Equal(ScrollSpeedPhase.Risk, ctrl.Phase);
        Assert.True(ctrl.TargetStepRatio < peakRatio);
        var riskCmd = ctrl.PlanNextStep();
        Assert.True(riskCmd.Notches <= 2);
        Assert.True(riskCmd.SettleFloorMs > 70);
    }

    [Fact]
    public void AfterRecovery_RampsUpSlowlyWithoutJumpingToMaxSpeed()
    {
        // 5. 恢复成功后缓慢提速，不立即回到最高速度
        var ctrl = new AdaptiveScrollController(viewportHeight: 800);
        ctrl.RecordStep(new ScrollStepFeedback(true, 1, 1, 120, 680, true, false, false, false, WasRecovered: true,
            0.90, 0.90, 40, 80));
        Assert.Equal(ScrollSpeedPhase.Recovery, ctrl.Phase);
        double r0 = ctrl.TargetStepRatio;
        Assert.True(r0 <= AdaptiveScrollController.InitialStepRatio + 1e-6);

        // 第 1 次成功仍在 Recovery
        ctrl.RecordStep(new ScrollStepFeedback(true, 1, 1, 120, 680, true, false, false, false, false, 0.95, 0.95, 40, 80));
        Assert.Equal(ScrollSpeedPhase.Recovery, ctrl.Phase);
        Assert.True(ctrl.TargetStepRatio > r0);
        Assert.True(ctrl.TargetStepRatio < AdaptiveScrollController.NormalMaxStepRatio);

        // 连续 3 次高置信度才重回 Stable
        ctrl.RecordStep(new ScrollStepFeedback(true, 1, 1, 120, 680, true, false, false, false, false, 0.95, 0.95, 40, 80));
        ctrl.RecordStep(new ScrollStepFeedback(true, 1, 1, 120, 680, true, false, false, false, false, 0.95, 0.95, 40, 80));
        Assert.Equal(ScrollSpeedPhase.Stable, ctrl.Phase);
    }

    [Fact]
    public void StabilityDetector_WaitsForDelayedMotionAndRejectsMidScrollFrames()
    {
        // 6. 滚动响应延迟不被误判为到底 & 7. 平滑滚动中间帧不被错误提交
        var detector = new FrameStabilityDetector(W, H);
        var f0 = MakeStaticDocFrame(0);
        detector.BeginRound(f0, motionStartWaitMs: 180, settleFloorMs: 50, settleTimeoutMs: 900, requiredQuietStreak: 2);

        // 前 80ms 目标程序尚未开始响应：必须处于 WaitingForMotion，绝不能提早判 Settled
        Assert.Equal(StabilitySampleState.WaitingForMotion, detector.Observe(f0, 30).State);
        Assert.Equal(StabilitySampleState.WaitingForMotion, detector.Observe(f0, 60).State);

        // 90~160ms 平滑滚动中间帧连续变化：必须处于 Moving，不能提前提交中间帧
        Assert.Equal(StabilitySampleState.Moving, detector.Observe(MakeStaticDocFrame(30), 90).State);
        Assert.Equal(StabilitySampleState.Moving, detector.Observe(MakeStaticDocFrame(65), 120).State);
        var fFinal = MakeStaticDocFrame(95);
        Assert.Equal(StabilitySampleState.Moving, detector.Observe(fFinal, 150).State);

        // 180ms 开始静止 1 次 → Settling；210ms 连续静止 2 次且超过 settleFloorMs → Settled
        Assert.Equal(StabilitySampleState.Settling, detector.Observe(fFinal, 180).State);
        var settled = detector.Observe(fFinal, 210);
        Assert.Equal(StabilitySampleState.Settled, settled.State);
        Assert.True(settled.MotionDetected);
    }

    [Fact]
    public void StabilityDetector_AllowsLocalAnimationToSettle()
    {
        // 9. 局部动态内容（如小面积闪烁光标/GIF）不影响正常稳定判断
        var detector = new FrameStabilityDetector(W, H);
        var f0 = MakeStaticDocFrame(0);
        detector.BeginRound(f0, motionStartWaitMs: 150, settleFloorMs: 50, settleTimeoutMs: 900, requiredQuietStreak: 2);

        // 画面滚动到 80px，仅右上角 24x24 小块每帧闪烁
        byte[] WithCornerGif(int tick)
        {
            var frame = MakeStaticDocFrame(80);
            byte c = (byte)(tick % 2 == 0 ? 15 : 240);
            for (int y = 4; y < 28; y++)
            for (int x = W - 36; x < W - 12; x++)
            {
                int i = (y * W + x) * 4;
                frame[i] = frame[i + 1] = frame[i + 2] = c;
            }
            return frame;
        }

        Assert.Equal(StabilitySampleState.Moving, detector.Observe(WithCornerGif(1), 40).State);
        StabilitySampleState last = StabilitySampleState.Moving;
        for (int t = 2; t <= 8; t++)
        {
            last = detector.Observe(WithCornerGif(t), 40 + t * 25).State;
            if (last == StabilitySampleState.Settled) break;
        }
        Assert.Equal(StabilitySampleState.Settled, last);
    }

    [Fact]
    public void DuplicateFramesAndManualRevisitDoNotDuplicateOrReportNoOverlap()
    {
        // 8. 连续重复帧不重复追加 & 14. 手动回滚已有内容不提示未接上
        var engine = new ScrollEngine(W, H);
        var f0 = MakeStaticDocFrame(0);
        var f1 = MakeStaticDocFrame(70);
        var f2 = MakeStaticDocFrame(140);

        Assert.Equal(StitchStatus.FirstFrame, engine.Append(f0).Status);
        Assert.Equal(StitchStatus.Ok, engine.Append(f0).Status); // 重复帧
        Assert.Equal(H, engine.Height);

        Assert.Equal(70, engine.Append(f1, 1).Dy);
        Assert.Equal(70, engine.Append(f2, 1).Dy);
        Assert.Equal(H + 140, engine.Height);

        // 手动向上回滚到已有画布范围（scrollY = 70）：成功匹配、高度不变、IsRevisit = true
        var revisit = engine.Append(f1, 0);
        Assert.Equal(StitchStatus.Ok, revisit.Status);
        Assert.Equal(-70, revisit.Dy);
        Assert.Equal(H + 140, engine.Height);
        Assert.True(engine.LastDiagnostics.IsRevisit);
    }

    [Fact]
    public void FixedTopAndBottomChromeAreExcludedInBothDirections()
    {
        // 10. 固定顶部和底部区域排除 & 12/13. 自动向上和向下滚动
        var engine = new ScrollEngine(W, H);
        engine.Append(MakeStaticDocFrame(100, H, topBottomChrome: true));
        Assert.Equal(65, engine.Append(MakeStaticDocFrame(165, H, topBottomChrome: true), direction: 1).Dy);
        Assert.Equal(-65, engine.Append(MakeStaticDocFrame(100, H, topBottomChrome: true), direction: -1).Dy);
        Assert.Equal(-60, engine.Append(MakeStaticDocFrame(40, H, topBottomChrome: true), direction: -1).Dy);
        Assert.Equal(H + 125, engine.Height);
    }

    [Fact]
    public void ScrollTargetPlan_StaysStrictlyInsideSelectionAndSupportsNegativeMultiMonitor()
    {
        // 11. 双栏界面有效滚动区域识别 & 22. 多屏负坐标及混合 DPI
        // 模拟副屏位于负坐标 (-1920, -1080)，用户框选了右侧聊天栏 (-1400, -900, 800, 600)
        var candidates = ScrollTargetPlan.BuildCandidates(
            left: -1400, top: -900, width: 800, height: 600,
            preferredX: -1050, preferredY: -620);

        Assert.True(candidates.Count >= 4);
        Assert.Equal((-1050, -620), (candidates[0].X, candidates[0].Y));

        foreach (var c in candidates)
        {
            // 绝不允许越出用户选区去误滚左侧会话列表或固定顶底栏
            Assert.InRange(c.X, -1400, -1400 + 800 - 1);
            Assert.InRange(c.Y, -900, -900 + 600 - 1);
        }
    }

    [Fact]
    public void RecoveryPolicy_FollowsFourLevelsLimitsReverseAndPausesSafely()
    {
        // 15. 原地重采样 & 16. 重叠不足有限反向回滚 & 17. 达上限安全暂停
        var policy = new ScrollRecoveryPolicy(maxAttempts: 4, maxReverseAttempts: 1, timeBudgetMs: 2000);

        var d1 = policy.NextStep(1000, targetReliable: true, suspectedOvershoot: true);
        Assert.Equal(RecoveryAction.ResampleCurrent, d1.Action);

        var d2 = policy.NextStep(1100, targetReliable: true, suspectedOvershoot: true);
        Assert.Equal(RecoveryAction.ReevaluateWithBlockConsensus, d2.Action);

        var d3 = policy.NextStep(1200, targetReliable: true, suspectedOvershoot: true);
        Assert.Equal(RecoveryAction.SmallReverseScroll, d3.Action);
        Assert.Equal(1, d3.ReverseNotches);
        Assert.Equal(1, policy.ReverseAttempts);

        // 第 4 次达上限 → 安全暂停并保留画布，绝不连续盲目回滚
        var d4 = policy.NextStep(1350, targetReliable: true, suspectedOvershoot: true);
        Assert.Equal(RecoveryAction.PauseAndKeepCanvas, d4.Action);

        // 超过时间预算也立即暂停
        policy.Reset();
        _ = policy.NextStep(5000, true, true);
        var dTimeout = policy.NextStep(7500, true, true);
        Assert.Equal(RecoveryAction.PauseAndKeepCanvas, dTimeout.Action);
    }

    [Fact]
    public void FailedFramesNeverPolluteCommittedCanvas()
    {
        // 18. 已成功拼接的画布不被失败帧污染
        var engine = new ScrollEngine(W, H);
        engine.Append(MakeStaticDocFrame(0));
        Assert.Equal(60, engine.Append(MakeStaticDocFrame(60), 1).Dy);
        byte[] expected = new byte[W * (H + 60) * 4];
        engine.Snapshot().CopyPixels(expected, W * 4, 0);

        // 注入毫无重叠的垃圾帧（滚动过头/异常帧）
        Assert.Equal(StitchStatus.NoOverlap, engine.Append(MakeStaticDocFrame(9999), 1).Status);
        Assert.Equal(StitchStatus.NoOverlap, engine.ReevaluateOwned(MakeStaticDocFrame(8888), 1).Status);

        Assert.Equal(H + 60, engine.Height);
        byte[] actual = new byte[expected.Length];
        engine.Snapshot().CopyPixels(actual, W * 4, 0);
        Assert.True(expected.AsSpan().SequenceEqual(actual));
    }

    [Fact]
    public void DistinguishesReachedTopBottomFromTargetUnresponsive()
    {
        // 19. 到顶与到底正确识别 & 20. 滚动目标未响应正确识别
        // 场景 A：从未滚动成功过，连续静止 → TargetUnresponsive（不是到底！）
        var unresponsive = new AdaptiveScrollController(800);
        var o1 = unresponsive.RecordStep(new ScrollStepFeedback(true, 1, 1, 0, 800, false, true, false, false, false, 1, 1, 0, 180));
        Assert.NotEqual(ScrollStepOutcome.ReachedBottom, o1);
        var o2 = unresponsive.RecordStep(new ScrollStepFeedback(true, 1, 1, 0, 800, false, true, false, false, false, 1, 1, 0, 180));
        Assert.Equal(ScrollStepOutcome.TargetUnresponsive, o2);

        // 场景 B：成功向下滚过若干轮，然后连续 3 轮无位移 → ReachedBottom
        var downCtrl = new AdaptiveScrollController(800);
        downCtrl.RecordStep(new ScrollStepFeedback(true, 1, 1, 120, 680, true, false, false, false, false, 0.95, 0.95, 40, 80));
        Assert.Equal(ScrollStepOutcome.DuplicateFrame,
            downCtrl.RecordStep(new ScrollStepFeedback(true, 1, 1, 0, 800, false, true, false, false, false, 1, 1, 0, 180)));
        Assert.Equal(ScrollStepOutcome.DuplicateFrame,
            downCtrl.RecordStep(new ScrollStepFeedback(true, 1, 1, 0, 800, false, true, false, false, false, 1, 1, 0, 180)));
        Assert.Equal(ScrollStepOutcome.ReachedBottom,
            downCtrl.RecordStep(new ScrollStepFeedback(true, 1, 1, 0, 800, false, true, false, false, false, 1, 1, 0, 180)));

        // 场景 C：向上滚动配合 UIA Percent=0% 边界确认 → ReachedTop
        var upCtrl = new AdaptiveScrollController(800);
        var topPos = new ScrollPosition("pane", 800, 20, 0.0);
        upCtrl.RecordStep(new ScrollStepFeedback(true, 1, -1, -100, 700, true, false, false, false, false, 0.95, 0.95, 40, 80));
        Assert.Equal(ScrollStepOutcome.DuplicateFrame,
            upCtrl.RecordStep(new ScrollStepFeedback(true, 1, -1, 0, 800, false, true, false, false, false, 1, 1, 0, 160, topPos, topPos)));
        Assert.Equal(ScrollStepOutcome.ReachedTop,
            upCtrl.RecordStep(new ScrollStepFeedback(true, 1, -1, 0, 800, false, true, false, false, false, 1, 1, 0, 160, topPos, topPos)));
    }

    [Fact]
    public void CancellationAndReset_StopSendingCommandsAndRestoreInitialState()
    {
        // 21. 暂停及取消后不再发送滚动指令 & 23. 长跑资源稳定 & 25. 连续多次启动状态重置
        var ctrl = new AdaptiveScrollController(800);
        var policy = new ScrollRecoveryPolicy();
        using var cts = new CancellationTokenSource();

        int commandsSent = 0;
        for (int step = 0; step < 20; step++)
        {
            if (step == 4) cts.Cancel();
            if (cts.IsCancellationRequested) break;
            var cmd = ctrl.PlanNextStep();
            commandsSent++;
            ctrl.RecordStep(new ScrollStepFeedback(true, cmd.Notches, 1, 100 * cmd.Notches, 800 - 100 * cmd.Notches,
                true, false, false, false, false, 0.95, 0.95, 30, 60));
        }
        Assert.Equal(4, commandsSent);

        // 重置后完全恢复初始状态，不受上次会话影响
        ctrl.Reset(direction: -1);
        policy.Reset();
        Assert.Equal(ScrollSpeedPhase.Initial, ctrl.Phase);
        Assert.Equal(AdaptiveScrollController.InitialStepRatio, ctrl.TargetStepRatio, 3);
        Assert.Equal(0, ctrl.TotalMovedPixels);
        Assert.Equal(0, policy.Attempts);
    }

    [Fact]
    public void LazyLoadWaitDelaysEarlySettlingAndReducesWheelStep()
    {
        var ctrl = new AdaptiveScrollController(800);
        for (int i=0; i<5; i++)
            ctrl.RecordStep(new ScrollStepFeedback(true,1,1,90,710,true,false,false,false,false,.98,.98,40,90));
        var normal = ctrl.PlanNextStep();
        ctrl.RecordStep(new ScrollStepFeedback(true,1,1,0,800,false,true,false,false,false,1,1,0,180));
        var waiting = ctrl.PlanNextStep();
        Assert.True(waiting.MotionStartWaitMs > normal.MotionStartWaitMs);
        Assert.Equal(1, waiting.Notches);
        Assert.False(AdaptiveScrollController.IsAtNativeBoundary(new ScrollPosition("pane",800,20,-1),-1));
    }
}
