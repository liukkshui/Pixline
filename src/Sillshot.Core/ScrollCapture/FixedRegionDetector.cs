namespace Sillshot.Core.ScrollCapture;

/// <summary>
/// 固定区域自动检测（v0.5.4）。
///
/// 解决的问题：网页/聊天窗口顶部有标题栏、底部有输入框，这两块在滚动时**完全不动**。
/// 如果不把它们排除，行匹配会一直粘在固定区域上，导致「滚了半天只拼出一小条」或拼错。
///
/// 现有实现只有 <see cref="ScrollCaptureOptions.IgnoreTopRatio"/>（固定跳顶部 12%），
/// 既不能自适应，也完全没有底部排除。本类通过**两帧差分**找出真正不动的那几行：
/// 在两帧之间内容移动了 dy 行的前提下，固定区域的行在原位一动不动（差分为 0），
/// 而滚动区域的所有行都会因为内容变化而出现明显差分。
///
/// 纯逻辑，不依赖 WPF，可单测。
/// </summary>
public static class FixedRegionDetector
{
    /// <summary>
    /// 判定一行「没变」的阈值：该行所有通道的平均绝对差小于它就认为这一行没动。
    ///
    /// **v0.5.15 从 3 放宽到 8**，理由是实测出来的：
    ///
    /// 微信聊天窗口的输入框区域是浅灰底 (250,250,250)，而滚动经过的聊天气泡背景
    /// 也会落在 (247,247,247) 一带 —— 两者只差 3 级。取 3 时，输入框的顶部分隔线
    /// (222,222,222) 会在某些帧被判成「变了」，导致底部固定区被截断成很小一段：
    ///
    /// <code>
    /// 实测日志：底=2.7% / 底=6.4% / 底=3.0%   ← 检测值
    /// 真实值：  底≈21%（微信输入框 + 工具条）  ← 帧底部 120px 恒定不变
    /// </code>
    ///
    /// 后果很严重：没被排除的输入框分隔线（247/222/244 三行）被当成普通内容，
    /// **每贴一帧就复制一条**，拼出来就是精确每 50px 一条的灰色横线
    /// （实测 650x943 的长图里有 27 条，横贯全宽）。
    ///
    /// 放宽到 8 的安全性：真实滚动区的行位移至少几十像素，内容变化远大于 8 级；
    /// 而抗锯齿抖动通常在 ±1~2 级。8 仍能清楚区分「没动」与「动了」。
    /// </summary>
    public const int RowUnchangedThreshold = 8;

    /// <summary>
    /// 检测结果。
    /// </summary>
    /// <param name="TopRows">顶部连续不动的行数。</param>
    /// <param name="BottomRows">底部连续不动的行数。</param>
    /// <param name="Valid">检测是否有效（false 时调用方应退回固定比例策略）。</param>
    public readonly record struct Result(int TopRows, int BottomRows, bool Valid);

    /// <summary>
    /// 用两帧检测固定区域。
    ///
    /// **前提**：调用方必须保证这两帧之间内容确实滚动了（dy != 0）。
    /// 如果两帧完全相同（没滚），整帧都会被判成固定区域——那不是 bug，是输入无效，
    /// 所以 dy == 0 时直接返回无效结果。
    ///
    /// 算法：
    /// 1. 逐行算 `prev` 与 `cur` 的平均绝对差；
    /// 2. 从顶部往下数连续「差 < 阈值」的行 → TopRows；
    /// 3. 从底部往上数连续「差 < 阈值」的行 → BottomRows；
    /// 4. 两者不能重叠（重叠说明整帧都没动，判无效）。
    ///
    /// 只采样行内一部分列（每 4 列取 1）来降成本：固定区域判定不需要全精度，
    /// 而每次滚动都要调用，全像素扫描在 4K 长页面上会拖慢抓帧。
    /// </summary>
    /// <param name="prev">上一帧 BGRA 像素。</param>
    /// <param name="cur">当前帧 BGRA 像素。</param>
    /// <param name="width">帧宽。</param>
    /// <param name="height">帧高。</param>
    /// <param name="dy">两帧间的内容位移（行）。0 表示没滚动，直接判无效。</param>
    /// <param name="leftPixels">左侧要跳过的像素（通常是滚动条）。</param>
    /// <param name="rightPixels">右侧要跳过的像素。</param>
    public static Result Detect(
        byte[] prev, byte[] cur, int width, int height,
        int dy, int leftPixels = 0, int rightPixels = 0)
    {
        if (prev is null || cur is null) return new Result(0, 0, false);
        if (width <= 0 || height <= 0) return new Result(0, 0, false);
        if (dy == 0) return new Result(0, 0, false);

        var minBytes = (long)width * height * 4;
        if (prev.LongLength < minBytes || cur.LongLength < minBytes)
            return new Result(0, 0, false);

        var x0 = Math.Max(0, leftPixels);
        var x1 = Math.Min(width, width - rightPixels);
        if (x1 - x0 < 8) return new Result(0, 0, false);

        // 每 4 列取 1，够用且快
        var step = 4;

        var rowDiff = new int[height];
        for (var y = 0; y < height; y++)
        {
            var rowStart = y * width * 4;
            long sum = 0;
            var samples = 0;

            for (var x = x0; x < x1; x += step)
            {
                var i = rowStart + x * 4;
                // 只比 BGR 三通道：alpha 一般不参与界面差异，且可能恒为 255
                sum += Math.Abs(prev[i] - cur[i]);
                sum += Math.Abs(prev[i + 1] - cur[i + 1]);
                sum += Math.Abs(prev[i + 2] - cur[i + 2]);
                samples += 3;
            }

            rowDiff[y] = samples == 0 ? 0 : (int)(sum / samples);
        }

        // 顶部连续不动
        var top = 0;
        while (top < height && rowDiff[top] < RowUnchangedThreshold) top++;

        // 底部连续不动
        var bottom = 0;
        while (bottom < height - top && rowDiff[height - 1 - bottom] < RowUnchangedThreshold) bottom++;

        // 整帧都没动（或几乎没动）：输入无效
        if (top + bottom >= height) return new Result(0, 0, false);

        // 固定区域占满大半帧时也不可信——真实场景里有效滚动区总得占得住多数
        if (top + bottom > height * 3 / 4) return new Result(0, 0, false);

        return new Result(top, bottom, true);
    }

    /// <summary>
    /// 不依赖 dy 的固定区检测（v0.5.12）。
    ///
    /// **为什么必须有这个重载**：原来的 <see cref="Detect"/> 要求调用方提供 dy，
    /// 且 dy==0 直接判无效。而 <see cref="Sillshot.ScrollCapture"/> 侧只在
    /// `Status == Ok && dy != 0` 时才调用它 —— 这就造成了死锁：
    ///
    /// <code>
    /// 固定底栏没排除 → 匹配粘在底栏上 → NoOverlap → 不触发检测 → 底栏永远不排除
    /// </code>
    ///
    /// 实测（真实微信窗口，41 帧）：28 帧 NoOverlap，固定区检测触发 **0 次**，
    /// 最终只拼出 1.75x，而截图里底栏被反复拼进去。
    ///
    /// 这个重载只看「两帧之间哪些行完全没变」，**不需要知道 dy**：
    /// 固定区域（标题栏、输入框、工具条）在任何两帧之间都是逐像素相同的，
    /// 而滚动区的所有行都会因为内容位移而变化。所以纯粹的行差分就够。
    ///
    /// 判据比 <see cref="Detect"/> 更保守，避免把「没滚动」误判成「全帧固定」：
    /// - 固定区不能占满全帧（至少要留 15% 的可滚动区）
    /// - 必须至少找到一段连续固定行，否则返回无效
    /// </summary>
    /// <param name="prev">上一帧 BGRA。</param>
    /// <param name="cur">当前帧 BGRA。</param>
    /// <param name="width">帧宽。</param>
    /// <param name="height">帧高。</param>
    /// <param name="leftPixels">左侧跳过像素（滚动条等）。</param>
    /// <param name="rightPixels">右侧跳过像素。</param>
    public static Result DetectStatic(
        byte[] prev, byte[] cur, int width, int height,
        int leftPixels = 0, int rightPixels = 0)
    {
        if (prev is null || cur is null) return new Result(0, 0, false);
        if (width <= 0 || height <= 0) return new Result(0, 0, false);

        var minBytes = (long)width * height * 4;
        if (prev.LongLength < minBytes || cur.LongLength < minBytes)
            return new Result(0, 0, false);

        var x0 = Math.Max(0, leftPixels);
        var x1 = Math.Min(width, width - rightPixels);
        if (x1 - x0 < 8) return new Result(0, 0, false);

        var step = 4;
        var rowDiff = new int[height];
        for (var y = 0; y < height; y++)
        {
            var rowStart = y * width * 4;
            long sum = 0;
            var samples = 0;
            for (var x = x0; x < x1; x += step)
            {
                var i = rowStart + x * 4;
                sum += Math.Abs(prev[i] - cur[i]);
                sum += Math.Abs(prev[i + 1] - cur[i + 1]);
                sum += Math.Abs(prev[i + 2] - cur[i + 2]);
                samples += 3;
            }
            rowDiff[y] = samples == 0 ? 0 : (int)(sum / samples);
        }

        var top = 0;
        while (top < height && rowDiff[top] < RowUnchangedThreshold) top++;

        var bottom = 0;
        while (bottom < height - top && rowDiff[height - 1 - bottom] < RowUnchangedThreshold) bottom++;

        // v0.5.16：**固定尾带必须保住**。
        //
        // 实测（微信长截图 650x563）：灰线正好落在帧尾倒数第 4~2 行
        // （y=559/560/561，颜色 247/222/244），两帧之间完全相同 ——
        // 它是输入框上方的分隔线，属于界面结构。
        //
        // 但下面的「全帧不变 / 超过 85%」两条防呆会把它否掉：
        // 输入框占满帧下部一大块时 top+bottom 很容易越界，于是返回无效，
        // 分隔线被当成普通内容，**每贴一帧复制一条**，
        // 长图里就是精确每 dy 一条、横贯全宽的灰色横线。
        //
        // 这里先算出「帧尾连续不变行」作为硬下限，再叠加原有防呆：
        // 防呆只裁剪顶部、不清零底部。尾带是纯行差分、与 dy 无关，可靠。
        var tailStatic = 0;
        while (tailStatic < height && rowDiff[height - 1 - tailStatic] < RowUnchangedThreshold)
            tailStatic++;

        // v0.5.16 诊断：把底部若干行的实际差值写到文件，
        // 判断「tailStatic 为什么这么小」是阈值问题还是比较的两帧不对。
        // 由 SILLSHOT_DUMP_LONG 控制，默认不产生任何开销。
        if (Environment.GetEnvironmentVariable("SILLSHOT_DUMP_LONG") is { } dumpDir)
        {
            try
            {
                var tail = string.Join(",", Enumerable.Range(0, Math.Min(12, height))
                    .Select(k => rowDiff[height - 1 - k]));
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(dumpDir, "fixedregion-probe.txt"),
                    $"h={height} tailStatic={tailStatic} bottom={bottom} top={top} " +
                    $"末尾12行差值(自底向上)={tail}\n");
            }
            catch { /* 调试通道，失败不影响主流程 */ }
        }

        // 尾带占比过大（>60%）说明画面几乎没动，这种检测不可信
        if (tailStatic > height * 60 / 100) tailStatic = 0;

        var keepBottom = Math.Max(bottom, tailStatic);

        // 全帧都不变 = 没滚动，无法判断固定区边界
        if (top + bottom >= height)
            return keepBottom >= 2
                ? new Result(0, keepBottom, true)
                : new Result(0, 0, false);

        // 固定区超过 85%：留不出足够可滚动区。仍保住尾带（上限 1/3 帧）。
        if (top + bottom > height * 85 / 100)
            return keepBottom >= 2
                ? new Result(0, Math.Min(keepBottom, height / 3), true)
                : new Result(0, 0, false);

        // 什么都没找到 = 没有固定区（或者两帧差异太均匀）
        if (top == 0 && keepBottom == 0) return new Result(0, 0, false);

        return new Result(top, keepBottom, true);
    }

    /// <summary>
    /// 把检测结果转成比例，便于直接写进 <see cref="ScrollCaptureOptions"/>。
    /// </summary>
    public static (double TopRatio, double BottomRatio) ToRatios(Result result, int height)
    {
        if (!result.Valid || height <= 0) return (0, 0);

        var top = (double)result.TopRows / height;
        var bottom = (double)result.BottomRows / height;

        // 夹到 [0, 0.5]：任何一侧固定区超过半屏都不正常，宁可不用
        return (Math.Clamp(top, 0, 0.5), Math.Clamp(bottom, 0, 0.5));
    }
}
