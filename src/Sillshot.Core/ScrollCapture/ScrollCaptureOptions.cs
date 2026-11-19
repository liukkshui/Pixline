namespace Sillshot.Core.ScrollCapture;

/// <summary>
/// 长截图参数（v0.4.0）。默认值参考 jietuba 的 longstitch 调用参数。
/// </summary>
public sealed class ScrollCaptureOptions
{
    /// <summary>
    /// 最小重叠比例：重叠行数要占较短序列的这个比例才算有效。
    /// jietuba 默认 0.01——很宽松，因为它靠「多候选 + 拒绝缩短」纠错，而不是靠卡阈值。
    /// </summary>
    public double MinOverlapRatio = 0.01;

    /// <summary>
    /// 新帧顶部要跳过的比例（固定标题栏）。
    /// 网页/编辑器常有 sticky header，不跳过会让匹配永远粘在标题栏上。
    /// </summary>
    public double IgnoreTopRatio = 0.12;

    /// <summary>
    /// 新帧底部要跳过的比例（固定底栏 / 输入框 / 状态栏）。
    ///
    /// 聊天窗口底部有输入框、网页底部有浮动工具条，这些区域滚动时**完全不动**。
    /// 不排除的话，行匹配会粘在底栏上，拼出来的图要么重复一段、要么位移判错。
    ///
    /// **默认 0.0**：不能改变 v0.5.3 及以前的既有行为（有测试依赖原逻辑）。
    /// 运行时由 <see cref="FixedRegionDetector"/> 自动检测后写进这里。
    /// </summary>
    public double IgnoreBottomRatio = 0.0;

    /// <summary>
    /// 是否用两帧差分**自动检测**顶/底固定区域（v0.5.4，默认开）。
    ///
    /// 开着时，检测成功的结果会覆盖 <see cref="IgnoreTopRatio"/> /
    /// <see cref="IgnoreBottomRatio"/>；检测失败（没滚动、固定区过大等）
    /// 则保留这两个字段的原值作为兜底。
    /// 关掉它就完全退回固定比例策略，行为与 v0.5.3 一致。
    /// </summary>
    public bool EnableAutoFixedRegion = true;

    /// <summary>
    /// 是否支持**反向滚动**（向上翻页）拼接（v0.5.4，默认开）。
    ///
    /// 正向滚动是「上一帧的尾部 = 新帧的开头」；向上翻页时关系反过来。
    /// 关掉它，向上翻的行为与 v0.5.3 一致（判不出重叠 → 提示往回滚）。
    /// </summary>
    public bool EnableReverseScroll = true;

    // ───────── v0.5.5：ORB 特征匹配兜底（对齐 Snow Shot 的主通道）─────────

    /// <summary>
    /// 行哈希通道全部失败时，是否用 ORB 特征匹配再试一次（默认开）。
    ///
    /// 行哈希在「重复行内容」「淡色低对比」上会失效，ORB 用角点纹理能补上。
    /// 关掉它就退回 v0.5.4 行为（行哈希判不出就报 NoOverlap）。
    /// </summary>
    public bool EnableOrbFallback = true;

    /// <summary>
    /// ORB 每帧最多提取的特征数。
    ///
    /// **Snow Shot 用 2500，这里降到 1200**——有意偏离参考实现，理由：
    /// Snow Shot 的 ORB 是编译好的 Rust，还带 AVX2/NEON SIMD 加速；
    /// 我们是 C# 纯托管实现，2500 个特征的「提取 + 两两汉明距离」在 UI 线程上
    /// 会明显卡顿（实测 200ms 以上）。1200 在滚动截图场景足够——
    /// 它能提供几百个匹配观测，而验收门槛只要 8 个内点。
    ///
    /// 想要更高精度可以调回 2500，代价是每次走 ORB 兜底时更明显的卡顿。
    /// </summary>
    public int OrbMaxFeatures = 1200;

    /// <summary>
    /// ORB 分块边长（像素）。照抄 Snow Shot 的 <c>tile_size</c>（32）。
    ///
    /// 分块用于统计「空间分散度」：证据集中在少数块上说明可能是重复图案撞上的。
    /// </summary>
    public int OrbTileSize = 32;

    /// <summary>
    /// ORB 允许的最大位移占视口高度的比例。照抄 Snow Shot 的
    /// <c>max_motion_ratio</c>（0.6）——超过 60% 的位移视为不可信（跨屏跳转）。
    /// </summary>
    public double OrbMaxMotionRatio = 0.6;

    /// <summary>
    /// ORB 采纳所需的最低置信度。照抄 Snow Shot 的 <c>min_confidence</c>（0.65）。
    /// </summary>
    public double OrbMinConfidence = 0.65;

    /// <summary>长图高度上限（还会被像素预算进一步夹紧）。</summary>
    public int MaxCanvasHeight = 16384;

    /// <summary>
    /// 主通道失败时是否启用块级运动估计兜底（默认开）。
    ///
    /// 这是一个**逃生开关**：出问题能一键退回 v0.4.0 的行为
    /// （主通道判不出就明确报 <c>NoOverlap</c>），不需要改代码。
    /// </summary>
    public bool EnableTileFallback = true;

    /// <summary>块级估计器的参数（只在 <see cref="EnableTileFallback"/> 为真时用到）。</summary>
    public TileMotionOptions TileMotion = new();

    /// <summary>
    /// 是否启用惯性先验（默认开）。自动滚动时位移是渐进的，
    /// 上一轮的 dy 就是本轮最好的先验，命中即可跳过最贵的 LCS。
    /// </summary>
    public bool EnableInertialPrior = true;

    // ── 自动滚动（v0.5.8：对齐 MIUI 长截图的节奏）──

    /// <summary>
    /// 初始滚动步长占帧高的比例（v0.5.21 从 0.45 降到 0.30）。
    ///
    /// 实测（浏览器 1919x1020，按 A 一键到底）：
    /// 取 0.45 时首轮步长 459px，实际滚了 500px --> 重叠只剩 158/1020 = 15%。
    /// 15% 重叠已经贴着验收下限，任何一次抖动都会判 NoOverlap，断一层。
    ///
    /// 步长小一点更稳：0.30 给出 70% 重叠，匹配几乎不可能失败；
    /// 代价只是多跑几轮，而每轮只有几十毫秒，用户无感。
    /// 自适应会把步长慢慢放大到 <see cref="TargetOverlapRatio"/> 允许的上限。
    /// </summary>
    public double InitialStepRatio = 0.30;

    /// <summary>
    /// 自适应步长的目标重叠比例（v0.5.21 从 0.50 提到 0.65）。
    ///
    /// 0.50 意味着「滚半屏留半屏」，在浏览器这类长页面上留的余量偏少：
    /// 实测稳态重叠只有 15~24%，达不到 0.50 的目标。
    /// 提到 0.65 给匹配留足余量，也让「一次滚过头」的概率显著下降。
    /// </summary>
    public double TargetOverlapRatio = 0.65;

    /// <summary>
    /// 自适应步长的修正系数。
    /// 取 0.6 而不是 1.5：1.5 会让步长一两轮内就冲到帧高的 85%，
    /// 记事本这类「一屏只有十几行」的窗口会直接滚过头（实测第二轮就到底了）。
    /// 慢一点调整，宁可多滚几轮也不要一次跳过内容。
    /// </summary>
    public double WheelGain = 0.6;

    /// <summary>
    /// 长图总高度上限 = 帧高 × 本值（v0.5.8，移植 MIUI 的 8 屏上限）。
    ///
    /// MIUI 在 <c>broadcastCallback()</c> 里的判据：
    /// <code>
    /// isEnd = !canScrollVertically(v) || mTotalScrollDistance >= mScreenRect.height() * 8;
    /// </code>
    /// 桌面侧同样需要一个「滚太多就别滚了」的硬上限：
    /// 无限列表（社交信息流、日志窗口）永远滚不到底，没有这个上限会一直滚下去。
    /// 8 屏是 MIUI 的取值，实测够覆盖绝大多数文章/聊天记录。
    /// </summary>
    public int MaxScreensForAutoScroll = 8;

    /// <summary>
    /// 每轮滚动后的稳定等待上限（毫秒，v0.5.8 从 700 提到 900）。
    ///
    /// MIUI 用固定 <c>sendEmptyMessageDelayed(MSG_BROADCAST_CALLBACK, 200)</c>，
    /// 也就是「滚完等 200ms 再抓」。桌面侧滚动有惯性（尤其触摸板/平滑滚动），
    /// 200ms 往往还没停下，700ms 在高刷屏上偶尔也不够；900ms 覆盖惯性尾段，
    /// 同时不会让「一键到底」慢到不可接受。
    /// </summary>
    public int ConvergeTimeoutMs = 900;

    /// <summary>判定「画面停住」的位移门限（像素）。</summary>
    public int StableEpsilonPx = 2;

    /// <summary>收敛检测采样间隔（毫秒）。</summary>
    public int StableSampleMs = 16;

    /// <summary>连续几次「几乎不动」才算画面稳定。</summary>
    public int StableCountRequired = 3;

    /// <summary>连续几轮贴在原处不动才判「到底」。</summary>
    public int EndRoundsRequired = 2;

    /// <summary>
    /// 手动模式的抓帧间隔（毫秒，v0.5.21 从 30 降到 16）。
    ///
    /// 用户问「拼接频率能不能高一点」。30ms 意味着每秒只采 33 帧，
    /// 而一次滚轮动作在浏览器里 30~60ms 就走完了 —— 采样点很容易落在
    /// 「刚滚完一半」或「已经滚过头」的时刻，位移判不准。
    ///
    /// 16ms ≈ 60fps，与屏幕刷新同步，能采到每一次滚动动画的姿态。
    /// 成本可接受：单次 Append 实测 1~16ms（行哈希通道），
    /// 而 <see cref="Sillshot.ScrollCapture"/> 侧还有按耗时自适应的降频保护，
    /// 真跑不动时会自动拉回慢档。
    /// </summary>
    public int TimerIntervalMs = 16;
}
