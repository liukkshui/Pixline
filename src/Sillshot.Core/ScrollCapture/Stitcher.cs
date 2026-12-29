namespace Sillshot.Core.ScrollCapture;

/// <summary>一次拼接的结果状态。</summary>
public enum StitchStatus
{
    /// <summary>第一帧：建立画布。</summary>
    FirstFrame,

    /// <summary>拼接成功并已贴帧。</summary>
    Ok,

    /// <summary>没有达到阈值的重叠：这帧不可信，不贴。</summary>
    NoOverlap,

    /// <summary>已达高度上限：不贴。</summary>
    HeightLimit,
}

/// <summary>
/// 拼接结果。dy 是本次内容相对画布的位移：
/// <c>dy &gt; 0</c> 表示内容上移（往下翻页，画布向下长）；
/// <c>dy &lt; 0</c> 表示内容下移（往上翻页，新内容可能插到画布顶部之上）。
///
/// <see cref="OverlapIsExact"/> 区分「实测重叠」与「推测重叠」：
/// 主通道的重叠是 LCS 真的匹配出来的长度（精确）；
/// 块级兜底的重叠只是 <c>h - |dy|</c> 算出来的推测值（**不精确**）。
/// 这个位专门用来挡住「推测值被当成实测值拿去做滚轮步长标定」——
/// 标定错了会让后续轮次越滚越偏。
/// </summary>
public readonly record struct StitchResult(
    StitchStatus Status, int Dy, int OverlapRows, int ContentHeight, bool OverlapIsExact = true);

/// <summary>
/// 长截图拼接器（v0.4.0 起，v0.5.4 加入双向滚动与固定区域排除）。
///
/// 算法照 jietuba 的 <c>rust_libs/longstitch</c>：
/// 1. 每帧算**行哈希**（<see cref="RowHash"/>），把二维像素匹配降成一维序列匹配；
/// 2. 用 **LCS** 找两帧的重叠段，取前若干个候选（<see cref="RowSequenceMatch"/>）；
/// 3. **多候选纠错**：优先选「贴完不会让图变短」的候选——变短意味着匹配到了更上面
///    的内容，通常是回滚或误匹配，硬贴会把已有内容截掉；
/// 4. **只从画面尾部找重叠**：正常向下滚动时，上一帧的末尾一定出现在新帧的开头，
///    这样搜索空间小、也不会匹配到页面中部的重复内容。
///
/// v0.5.4 的两处扩展，都刻意做成**对既有正向路径零影响**：
/// - 匹配范围从整帧收紧成 <c>[skipTop, h - skipBottom)</c>，顶栏/底栏不参与匹配；
/// - 候选多了一个「上翻」类别（<c>newTop &lt; 0</c>），画布顶部插内容。
///   它默认开启但只在 <see cref="ScrollCaptureOptions.EnableReverseScroll"/> 为真时生效，
///   且**排在前进与回滚之后**，正向能判出来的情况结果与 v0.5.3 逐字节一致。
///
/// 与本项目上一版的 SAD 方案相比，这里不再需要「score 阈值」——
/// 行哈希按 8 归并后天然抗噪，匹配长度本身就是置信度。
/// </summary>
public sealed class Stitcher
{
    /// <summary>右侧要排除的列数占宽度的比例：滚动条通常就在这一带。</summary>
    private const double IgnoreRightRatio = 0.06;

    /// <summary>候选数量：多了稳，但每个都要做像素拼接判断。</summary>
    private const int TopCandidateCount = 5;

    /// <summary>
    /// 参与行匹配的最少行数。
    ///
    /// 跳掉顶栏与底栏后剩下的滚动区低于这个值就不做匹配——几行内容的匹配结果几乎必然
    /// 是巧合，宁可报「对不上」让用户重滚。取 16 = <see cref="BandCount"/> × 4，
    /// 刚好还够做一次四段空间分散校验。
    /// </summary>
    private const int MinMatchableRows = 16;

    /// <summary>
    /// 重叠区平均像素差（0~255 灰度级）的接受上限，超过就认为「这两段不是同一内容」。
    /// 真实界面重绘造成的差异通常在个位数。
    /// </summary>
    private const double MaxPixelError = 12.0;

    /// <summary>
    /// 两个方向（往下翻 / 往上翻）的最佳候选误差相差小于这个值时，判为**方向歧义**。
    ///
    /// 为什么需要它：两个方向是互逆假设，若它们都能以同样小的误差解释同一对帧
    /// （等距重复内容、镜像排版），方向本身就是不可判定的。此时必须说「拼不上」，
    /// 而不是挑误差略小的那个——挑错方向的后果是把整段内容拼到相反一侧，
    /// 比不拼糟糕得多。取 1.5 级灰度：真实方向确认时两个假设的误差会拉开到好几级。
    /// </summary>
    private const double DirectionAmbiguityMargin = 1.5;

    private readonly int _w;
    private readonly ScrollCaptureOptions _options;
    private readonly int _ignoreRightPixels;

    private byte[] _canvas = Array.Empty<byte>();
    private int _canvasRows;
    private int _contentH;
    private int _offset;
    private int _frameH;
    private byte[]? _lastFrame;

    public Stitcher(int width, ScrollCaptureOptions? options = null)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width), $"宽度必须为正：{width}");
        _w = width;
        _options = options ?? new ScrollCaptureOptions();
        _ignoreRightPixels = (int)(width * IgnoreRightRatio);
    }

    public int ContentHeight => _contentH;

    public int Offset => _offset;

    /// <summary>
    /// 上一帧的像素副本（只读用途）。
    ///
    /// 存在的理由：调用方要拿「上一帧 vs 当前帧」做两帧差分，才能测出哪几行是固定区域
    /// （顶栏/底栏在滚动时一动不动）。让调用方自己再存一份整帧等于白白多占几 MB，
    /// 而且两份拷贝有走样的风险——直接暴露这块只读引用最省。
    /// </summary>
    public byte[]? LastFrame => _lastFrame;

    /// <summary>
    /// 本次 Append 之前的那一帧（v0.5.12）。
    ///
    /// <see cref="LastFrame"/> 在 Append 末尾会被替换成当前帧，所以
    /// **Append 返回后再读 LastFrame 拿到的是当前帧本身**。
    /// 而固定区检测需要在 NoOverlap 时比较「刚才那两帧」——
    /// 那时 LastFrame 已经没用（prev == cur，差分恒为 0）。
    ///
    /// 这个属性保留 Append 开始时的旧帧引用，供这种「事后比较」使用。
    /// 下一轮 Append 会覆盖它。
    /// </summary>
    public byte[]? PreviousFrame { get; private set; }

    /// <summary>
    /// 上一轮被采纳的 dy（惯性先验）。自动滚动时位移是渐进的，
    /// 先试它命中率很高，可以跳过整个 LCS（那是每帧最贵的一步）。
    /// 符号与返回值里的 dy 一致：&gt;0 表示内容向上移（往下翻）。
    /// </summary>
    public int LastDy { get; private set; }

    /// <summary>
    /// 最近一次兜底估计的结论（诊断用，只读）。
    /// 只在主通道判不出、兜底真的跑过时才更新；否则为 <c>null</c>。
    ///
    /// 为什么加它：<see cref="MotionOutcome.Indeterminate"/> 与
    /// <see cref="MotionOutcome.NoMotion"/> 在 <see cref="StitchResult"/> 层都表现为
    /// <c>NoOverlap</c>，日志里分不开。有了它，调用方就能打一行
    /// 「这次是说不准，还是确实没动」，不影响任何公开契约。
    /// </summary>
    public MotionEstimate? LastFallbackEstimate { get; private set; }

    public int MaxCanvasHeight =>
        ScrollGeometry.MaxCanvasHeight(_w, _options.MaxCanvasHeight);

    /// <summary>
    /// 追加一帧（BGRA，宽必须等于构造时的宽度）。
    /// <see cref="StitchStatus.NoOverlap"/> / <see cref="StitchStatus.HeightLimit"/> 时画布完全不动。
    /// </summary>
    public StitchResult Append(ReadOnlySpan<byte> frame)
    {
        if (frame.Length == 0) throw new ArgumentException("帧为空", nameof(frame));
        if (frame.Length % (_w * 4) != 0)
            throw new ArgumentException($"帧长度 {frame.Length} 不是宽度 {_w} 的整数行", nameof(frame));

        var h = frame.Length / (_w * 4);

        if (_frameH == 0)
        {
            _frameH = h;
            EnsureCapacity(h);
            frame.CopyTo(new Span<byte>(_canvas, 0, frame.Length));
            _contentH = h;
            _offset = 0;
            _lastFrame = frame.ToArray();
            return new StitchResult(StitchStatus.FirstFrame, 0, h, _contentH);
        }

        if (h != _frameH)
            throw new ArgumentException($"帧高 {h} 与首帧 {_frameH} 不一致", nameof(frame));

        var cur = frame.ToArray();

        // 保留「本次比较的前一帧」，供 Append 返回后的固定区检测使用
        // （NoOverlap 路径会把 _lastFrame 换成 cur，事后就读不到旧帧了）。
        PreviousFrame = _lastFrame;

        var match = FindOverlap(_lastFrame!, cur);

        if (match is null)
        {
            // v0.5.9：**拼不上也要更新基准帧**。
            //
            // 原来失败就直接 return，_lastFrame 停在很久以前那一帧。用户滚快一点
            // 连续失败几次后，基准帧和当前画面之间已经隔了好几屏，
            // 之后每一帧都在跟一张「上个世纪的图」比对，永远不可能重叠上，
            // 整个会话就此报废 —— 这正是「滚快了就再也拼不上」的机制。
            //
            // 更新基准后，下一帧只需要跟「上一帧」比：即使这次跳过了内容，
            // 至少链路能重新接上，用户继续慢慢滚就能继续拼。
            //
            // 代价：跳过的内容确实丢了（画布上有一段缺失）。但这比「彻底卡死」
            // 好得多，且符合 QQ/微信的行为——滚太快时它们也会漏一段。
            //
            // ⚠ v0.5.12 试过「保留旧基准 4 帧」让刚学到的固定区生效，
            // 实测更差（失败帧 15 → 26）：旧基准不动，而画面已经往下滚了，
            // 两帧差距越拉越大，只会更对不上。这条路行不通，已回退。
            _lastFrame = cur;
            return new StitchResult(StitchStatus.NoOverlap, 0, 0, _contentH);
        }

        var (dy, startJ, overlap, overlapExact) = match.Value;

        // dy == 0 说明这帧与上一帧在位图层面重合：贴上去等于把同一段内容再写一遍，
        // 画布会无限变长、成品全是重复行。正常滚动不可能产生 dy == 0 的有效匹配。
        if (dy == 0)
        {
            // 同理：这帧与基准帧相同，基准帧本身无需更新（本来就是它），
            // 但必须显式保持，让调用方知道「这帧没被采纳」。
            return new StitchResult(StitchStatus.NoOverlap, 0, 0, _contentH);
        }

        var newTop = _offset + dy;

        if (newTop < 0)
        {
            // ── 上翻：新内容要插到画布顶部之上（v0.5.4）──
            // 只有「匹配到的东西落在画布 0 行以上」才走这里。若只是往回滚一点
            // （newTop 仍 >= 0），内容本来就在画布里，走下面的回滚路径即可 —— 插内容
            // 会凭空多出重复行。
            var prepend = -newTop;

            // 防呆：插入的行数不能超过新帧高度本身。
            // 超过就说明新帧整幅都在画布上方、两者根本不接壤（还来不及重叠），
            // 此时硬插会读越界、并留出一段与下文断开的空洞。宁可报对不上。
            if (prepend >= h)
            {
                return new StitchResult(StitchStatus.NoOverlap, 0, 0, _contentH);
            }

            var newContentH = prepend + _contentH;

            // 新帧贴到画布 0 行起，所以它的底边是 h；比现有内容更高才需要再补尾部。
            var targetHeight = Math.Max(newContentH, h);

            if (targetHeight > MaxCanvasHeight)
            {
                // 上翻同样受总高上限约束：超了整轮不贴，画布一动不动（已拼内容一条不丢）。
                return new StitchResult(StitchStatus.HeightLimit, 0, overlap, _contentH, overlapExact);
            }

            EnsureCapacity(targetHeight);

            // 已拼内容整体下移 prepend 行。Buffer.BlockCopy 底层是 memmove，
            // 源与目标重叠也安全，因此不必反向逐行拷贝。
            Buffer.BlockCopy(_canvas, 0, _canvas, prepend * _w * 4, _contentH * _w * 4);

            // 新帧最上面 prepend 行正是画布原先缺的那一段，放到 0 行起。
            Buffer.BlockCopy(cur, 0, _canvas, 0, prepend * _w * 4);
            _contentH = newContentH;

            if (h > _contentH)
            {
                // 理论上不会发生（能匹配上就说明有重叠），留作防御：补尾部而不是留空洞。
                var rows = h - _contentH;
                var src = new ReadOnlySpan<byte>(cur, _contentH * _w * 4, rows * _w * 4);
                src.CopyTo(new Span<byte>(_canvas, _contentH * _w * 4, rows * _w * 4));
                _contentH = h;
            }

            _offset = 0;
        }
        else
        {
            // ── 前进 / 回滚：与 v0.5.3 完全一致的原路径 ──
            var newBottom = newTop + h;
            if (newBottom > MaxCanvasHeight)
            {
                return new StitchResult(StitchStatus.HeightLimit, 0, overlap, _contentH, overlapExact);
            }

            if (newBottom > _contentH)
            {
                var copySrcStart = Math.Max(0, _contentH - newTop);
                var rows = h - copySrcStart;
                if (rows > 0)
                {
                    EnsureCapacity(newBottom);
                    var src = new ReadOnlySpan<byte>(cur, copySrcStart * _w * 4, rows * _w * 4);
                    src.CopyTo(new Span<byte>(_canvas, _contentH * _w * 4, rows * _w * 4));
                    _contentH = newBottom;
                }
            }

            _offset = Math.Max(0, newTop);
        }

        // 惯性先验：记下这一轮被采纳的位移。回滚/上翻时它会是负值，
        // 下一轮先验就指向正确的方向（不会永远只试「往前」）。
        LastDy = dy;

        _lastFrame = cur;
        return new StitchResult(StitchStatus.Ok, dy, overlap, _contentH, overlapExact);
    }

    /// <summary>生成最终位图（已 Freeze）。</summary>
    public System.Windows.Media.Imaging.BitmapSource ToBitmap()
    {
        if (_contentH <= 0) throw new InvalidOperationException("还没有任何内容");

        // v0.5.19：出图前剔除**重复出现的固定底栏**。
        //
        // 这是「长图里每 dy 一条灰色横线」的最终解法。
        //
        // 成因回顾：拼接时新帧只贴「新增部分」（copySrcStart 之后），
        // 但每帧的底部固定区（微信输入框上方的分隔线 247/222/244）都在
        // 新增部分里，于是**每贴一帧就往画布里塞一条**。
        // 实测 650x563 帧、dy=50 → 长图里每 50px 一条，共几十条。
        //
        // 试过在贴帧时裁掉底栏：会把画布戳出空洞（出现纯黑行），
        // 还破坏「ContentHeight == H + dy」这条既有约定。已回滚。
        //
        // 现在的做法是**事后清理**：找出「完全相同的整行」在纵向重复出现的
        // 模式，只保留第一次，其余删除。固定底栏的特征正是这样：
        // 它在长图里以固定间隔反复出现，且每一份逐像素完全相同。
        // 真实滚动内容几乎不可能满足这个条件（文字/图片每处都不同）。
        // 旧引擎仅在输出副本上清理，重复导出不得修改会话。
        var output = _canvas.AsSpan(0, _contentH * _w * 4).ToArray();
        var height = CollapseRepeatedStaticRows(output);
        if (height <= 0) height = _contentH;

        if (Environment.GetEnvironmentVariable("SILLSHOT_DUMP_LONG") is { } dd20)
        {
            try
            {
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(dd20, "collapse-probe.txt"),
                    $"清理前={_contentH} 清理后={height} 帧高={_frameH} block={MinRepeatBlockRows}\n");
            }
            catch { }
        }

        var bmp = new System.Windows.Media.Imaging.WriteableBitmap(
            _w, height, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null);
        bmp.WritePixels(
            new System.Windows.Int32Rect(0, 0, _w, height), output, _w * 4, 0);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>
    /// 把画布里「重复出现的同一段行」压成一份，返回清理后的高度。
    ///
    /// 判据刻意严格，避免误删真实内容：
    /// 1. 一段连续行（至少 <see cref="MinRepeatBlockRows"/> 行）在画布中
    ///    **至少出现 3 次**；
    /// 2. 每次出现的像素**逐字节完全相同**；
    /// 3. 出现间隔均匀（间隔落在 [帧高/2, 帧高*2] 内）——
    ///    固定底栏因为每次都跟着一帧走，间隔必然等于 dy 的整数倍。
    ///
    /// 只保留第一份，其余删除。删除后画布变短——这正是我们想要的：
    /// 那些重复的底栏本来就不该出现在长图里。
    /// </summary>
    private int CollapseRepeatedStaticRows(byte[] output)
    {
        var h = _contentH;
        // v0.5.20：这个提前返回曾是本功能失效的直接原因。
        //
        // 原来写的是 h < _frameH * 3 —— 意思是「至少三帧高才可能有重复」。
        // 但长图往往刚好略高于两帧（实测 1663 vs 帧高 563，3*563=1689 > 1663），
        // 于是整个清理被跳过，灰线一条没删。
        //
        // 真正需要的只是「画布上出现过 ≥3 次同一段」，两帧高就够了：
        // 帧高 563、dy=50 时，两帧高范围内会有约 20 次重复。
        if (h < _frameH * 2) return h;

        var rowBytes = _w * 4;
        var block = MinRepeatBlockRows;
        if (block > _frameH / 4) block = Math.Max(3, _frameH / 4);

        // 逐行做内容哈希，用于快速比对
        var hashes = new ulong[h];
        for (var y = 0; y < h; y++)
        {
            ulong hv = 1469598103934665603UL;   // FNV-1a 64
            var off = y * rowBytes;
            for (var i = 0; i < rowBytes; i++)
            {
                hv ^= output[off + i];
                hv *= 1099511628211UL;
            }
            hashes[y] = hv;
        }

        // 找一个「在画布里重复出现 ≥3 次、间隔均匀」的行块起点
        var removeRanges = new List<(int Start, int Len)>();

        var y2 = 0;
        while (y2 + block <= h)
        {
            // ⚠ 必须先排除「纯色空白段」。
            // 微信/网页里大片空白行逐字节完全相同，如果拿它们当重复单元，
            // 会把正常内容整段删掉。固定底栏虽然某些行是纯色，
            // 但作为一个 3 行块必然含有分隔线（不同颜色），所以要求块内**存在颜色变化**。
            var hasContent = false;
            for (var k = 1; k < block && !hasContent; k++)
            {
                if (hashes[y2 + k] != hashes[y2]) hasContent = true;
            }
            if (!hasContent) { y2++; continue; }

            // 这段是否是一个稳定的重复单元
            var occurrences = new List<int> { y2 };
            var probe = y2;
            // 记录上一次的间隔，后续要求间隔一致（固定底栏的复现间隔＝每次的 dy）
            var expectedGap = 0;
            while (true)
            {
                var next = -1;
                // 间隔搜索范围放宽到 [4, 帧高*2]：
                // 实测 dy 可能远小于帧高（微信每格只几十像素），
                // 原来从 frameH/2 起搜会完全错过这种情形。
                var gapFrom = expectedGap > 0 ? expectedGap : 4;
                var gapTo = expectedGap > 0 ? expectedGap : Math.Min(_frameH * 2, h - probe - block);
                for (var gap = gapFrom; gap <= gapTo; gap++)
                {
                    var cand = probe + gap;
                    if (cand + block > h) break;
                    var same = true;
                    for (var k = 0; k < block; k++)
                    {
                        if (hashes[cand + k] != hashes[y2 + k]) { same = false; break; }
                    }
                    if (same) { next = cand; break; }
                }
                if (next < 0) break;
                if (expectedGap == 0) expectedGap = next - probe;
                occurrences.Add(next);
                probe = next;
            }

            if (occurrences.Count >= 3)
            {
                // 保留第一次出现，删除后续所有出现（连同块本身）
                for (var oi = 1; oi < occurrences.Count; oi++)
                {
                    removeRanges.Add((occurrences[oi], block));
                }
                y2 = occurrences[^1] + block;
            }
            else
            {
                y2++;
            }
        }

        if (removeRanges.Count == 0) return h;

        // 按删除区间重建画布
        removeRanges.Sort((a, b) => a.Start.CompareTo(b.Start));
        var dst = 0;
        var src2 = 0;
        foreach (var (start, len) in removeRanges)
        {
            if (start < src2) continue;                 // 重叠区间，跳过
            var copyRows = start - src2;
            if (copyRows > 0)
            {
                Buffer.BlockCopy(output, src2 * rowBytes, output, dst * rowBytes, copyRows * rowBytes);
                dst += copyRows;
            }
            src2 = start + len;
        }
        if (src2 < h)
        {
            var tail = h - src2;
            Buffer.BlockCopy(output, src2 * rowBytes, output, dst * rowBytes, tail * rowBytes);
            dst += tail;
        }

        return dst;
    }

    /// <summary>判定「重复单元」的最少行数。太小容易撞上纯色空白行。</summary>
    private const int MinRepeatBlockRows = 3;

    /// <summary>
    /// 计算本帧要跳过的顶部行数与底部行数（v0.5.4）。
    ///
    /// 顶部 = 固定标题栏，底部 = 固定底栏 / 输入框。两者在滚动时都不动，
    /// 一旦参与匹配，LCS 会一直粘在它们身上，把位移判成 0 或判错方向。
    ///
    /// **三条防呆**（把有效区间压没比不排除更糟——那会让每一轮都匹配失败）：
    /// 1. 两者之和 >= 帧高时，退回「只跳顶部」；
    /// 2. 有效行数 &lt; <see cref="MinMatchableRows"/> 时，同样退回「只跳顶部」；
    /// 3. 负值归 0。
    /// </summary>
    /// <param name="frameH">帧高。</param>
    /// <param name="skipBottom">输出的底部跳过行数。</param>
    /// <returns>顶部跳过行数。</returns>
    private int SkipTopRows(int frameH, out int skipBottom)
    {
        var top = (int)(frameH * _options.IgnoreTopRatio);
        var bottom = (int)(frameH * _options.IgnoreBottomRatio);

        if (top < 0) top = 0;
        if (bottom < 0) bottom = 0;

        // 防呆 1：加起来吃掉整帧 → 只跳顶部
        if (top + bottom >= frameH)
        {
            bottom = 0;
            top = Math.Clamp(top, 0, Math.Max(0, frameH - MinMatchableRows));
        }

        // 防呆 2：有效行太少 → 放弃底部排除（顶部更常见也更危险，优先保住）
        if (frameH - top - bottom < MinMatchableRows)
        {
            bottom = 0;
            if (frameH - top < MinMatchableRows) top = 0;
        }

        skipBottom = bottom;
        return top;
    }

    /// <summary>
    /// 在上一帧与新帧之间找重叠，返回 (dy, 新帧匹配起点, 重叠行数, 是否实测) 或 null。
    ///
    /// 三类候选共用同一次 LCS：候选本身就给出 <c>prev[p] == cur[q]</c>，
    /// 而 <c>dy = p - q</c> 已经包含了方向信息——不需要为「上翻」再跑一遍
    /// 反向的序列匹配（那等于把同一件事算两次，还会让两个通道各自套一套阈值）。
    /// 真正需要区分的是**候选该被归到哪一类**，以及类与类冲突时怎么裁决：
    /// - <b>前进</b>：<c>newTop &gt;= 0</c> 且贴完越过现有底部 → 画布向下长；
    /// - <b>回滚</b>：<c>0 &lt;= newTop &lt; _offset</c> → 只移动视图，不贴帧；
    /// - <b>上翻</b>：<c>newTop &lt; 0</c> → 内容落在画布顶之上，要在顶部插新行。
    ///
    /// 三类按前进 → 上翻 → 回滚的顺序裁决（前进优先保证 v0.5.3 行为逐字节不变）；
    /// 前进与上翻同时成立时用帧级像素误差裁决，误差接近则判方向歧义返回 null，
    /// **绝不猜方向**。
    /// </summary>
    private (int Dy, int StartJ, int Overlap, bool Exact)? FindOverlap(byte[] prev, byte[] cur)
    {
        var h = _frameH;

        var skipTop = SkipTopRows(h, out var skipBottom);
        if (skipTop >= h) skipTop = 0;

        // ── 增强 1：惯性先验（在 LCS 之前短路）──
        // 自动滚动稳态下每轮位移几乎相同，上一轮的 dy 就是最好的猜测。
        //
        // **审阅轮的三处加强**（原实现只看 Error < 6.0，在重复行内容上会失效）：
        // 1. **必须同时开 EnableTileFallback**：这样 `EnableTileFallback=false`
        //    就是真正的一键退回 v0.4.0（否则只关一个开关，惯性先验还在悄悄改行为）。
        // 2. **不能只看误差**：周期 60 的重复行内容上 `Refine(P, P, guess=60)` 误差是 0，
        //    静止画面会被算成「完美对齐 60」。所以还要求命中结果与上一轮位移**同号且接近**
        //    —— 惯性先验的语义本来就是「这次大概还滚了差不多远」，不是「误差小就采纳」。
        // 3. **必须过「有进展」检查**：前进要越过现有底部，上翻要越过画布顶部。
        //    两者都不满足就说明这次「命中」只是把回滚或静止错认成了滚动。
        if (_options.EnableTileFallback && _options.EnableInertialPrior && LastDy != 0)
        {
            var prior = AlignmentRefiner.Refine(prev, cur, _w, _ignoreRightPixels, LastDy, searchRows: 2);

            // **歧义检查（Critical 2 的关键）**：
            // 如果「不动」（dy=0）也一样能完美解释这对帧，那按先验动就没有依据。
            // 周期 60 的重复行内容上，`Refine(P, P, guess=60)` 与 `Refine(P, P, guess=0)`
            // 误差**都是 0** —— 只看误差大小，会把静止画面当成又滚了 60 行。
            // 这条检查是必需的：Error<6.0 这个判据隐含「误差小 ⇒ 不太可能是巧合」，
            // 而重复行内容里误差恒为 0，该假设根本不成立。
            var atZero = AlignmentRefiner.Refine(prev, cur, _w, _ignoreRightPixels, 0, searchRows: 0);

            if (prior.Error < InertialPriorMaxError
                && atZero.Error > prior.Error + InertiaAmbiguityMargin
                && prior.Dy != 0
                && Math.Sign(prior.Dy) == Math.Sign(LastDy)
                && Math.Abs(prior.Dy - LastDy) <= InertiaToleranceRows)
            {
                var priorTop = _offset + prior.Dy;
                var predictedBottom = priorTop + h;

                var growsDown = priorTop >= 0 && predictedBottom >= _contentH;

                // 上翻：顶端越过画布顶，但**底边仍要够到画布**（newTop + h > 0）。
                // 少这一条就会走进「新帧整幅在画布上方」的越界路径。
                var growsUp = priorTop < 0 && predictedBottom > 0 && _options.EnableReverseScroll;

                if (growsDown || growsUp)
                {
                    var priorOverlap = (int)Math.Max(0, h - Math.Abs(prior.Dy));
                    if (priorOverlap > 0) return (prior.Dy, skipTop, priorOverlap, true);
                }
            }
        }

        // 用**分段均值哈希**做主匹配通道：把整行切成 32 段各求均值（每通道按 8 归并）。
        // 既抗住真实界面重绘带来的 ±几级像素差，又比「整行单一均值」少几个数量级的碰撞概率。
        // 逐像素指纹太严格——真实窗口滚动后同一行像素并非完全相等，
        // 用它做主通道会找不到重叠（实测记事本只匹配到 33 行，等于拼不动）。
        //
        // v0.5.4：匹配范围收紧成 [skipTop, h - skipBottom)，顶栏与底栏都不参与。
        var curMatchEnd = Math.Min(h, Math.Max(skipTop + MinMatchableRows, h - skipBottom));

        var curHashes = RowHash.ComputeRowSegmentHashes(cur, _w, skipTop, curMatchEnd, _ignoreRightPixels);

        // 上一帧：搜索窗口取两个帧高（下标先按 tailStart 平移），其中跳过底栏。
        // 取两个帧高是为了容忍回滚——往回滚时重叠位置会更靠前。
        // 上一帧的底栏同样要排除：它是固定内容，参与匹配会制造假候选。
        var prevMatchEnd = Math.Min(h, Math.Max(MinMatchableRows, h - skipBottom));
        var tailStart = Math.Max(0, h - h * 2);
        var prevHashes = RowHash.ComputeRowSegmentHashes(prev, _w, tailStart, prevMatchEnd, _ignoreRightPixels);

        if (curHashes.Length == 0 || prevHashes.Length == 0) return null;

        var candidates = RowSequenceMatch.FindTopCommonRuns(
            prevHashes, curHashes, _options.MinOverlapRatio, TopCandidateCount);

        if (candidates.Count == 0) return null;

        // 坐标换算：
        //   prevHashes[i] = 上一帧第 (tailStart + i) 行；curHashes[j] = 新帧第 (skipTop + j) 行。
        // 若 prev[p] == cur[q]，则画布行 (_offset + p) 对应新帧第 q 行，
        // 所以新帧顶端落在画布中的位置 = _offset + p - q。
        //
        // 打分接受（思路照 snow-apps 的 CandidateDiagnostics）：
        // 光「匹配够长」不足以说明这是真的滚动，必须同时满足三条：
        //   1) 匹配行占可用行数的比例够高（weighted share）
        //   2) 匹配在画面里**空间分散**（不止挤在某一处，否则是重复内容撞上）
        //   3) 对齐后相邻行确实一致（像素校验）
        // 三条不全满足就明确返回「没有可信运动」，**不要**退而求其次地返回一个假位移——
        // 那个假位移会被上层当成「滚不动 = 到底」，正是自动滚动过早收工的根因。
        var maxTopSlack = (int)(h * 0.20);

        // 每一类只保留**第一个**通过的候选：候选按长度降序，这与 v0.5.3 的
        // 「遇到第一个通过的就返回」完全等价，正向路径的结果因此逐字节不变。
        (int Dy, int StartJ, int Overlap)? forward = null;
        (int Dy, int StartJ, int Overlap)? upward = null;
        (int Dy, int StartJ, int Overlap)? rollback = null;

        foreach (var cand in candidates)
        {
            var p = tailStart + cand.Start1;
            var q = skipTop + cand.Start2;
            var newTop = _offset + p - q;
            var dy = p - q;

            // 1) 覆盖率：重叠必须占「上一帧可用区」的相当一部分。
            var share = cand.Length / (double)Math.Max(1, prevHashes.Length);
            if (share < MinInlierShare) continue;

            if (newTop < 0)
            {
                // 上翻：新内容在画布顶之上。
                if (!_options.EnableReverseScroll) continue;
                if (newTop + h <= 0) continue;          // 与画布完全没有交集，没有可贴的内容

                if (upward is not null) continue;       // 已够用，省掉后面的像素校验
                if (!VerifyCoverageAcrossBands(prev, cur, p, q, cand.Length, MinBandPass)) continue;
                if (!VerifyByPixels(prev, cur, p, q, cand.Length)) continue;

                upward = (dy, q, cand.Length);
                continue;
            }

            // 前进：贴完越过现有底部，画布会向下长。
            // newTop 不能比上一帧顶端落后超过 20% 帧高——那是误匹配，与 v0.5.3 一致地跳过。
            if (newTop >= _offset - maxTopSlack && newTop + h >= _contentH)
            {
                if (forward is not null) continue;
                if (!VerifyCoverageAcrossBands(prev, cur, p, q, cand.Length, MinBandPass)) continue;
                if (!VerifyByPixels(prev, cur, p, q, cand.Length)) continue;

                forward = (dy, q, cand.Length);
                continue;
            }

            // 回滚：仍在画布内，只移动视图、不贴帧。
            // 回滚距离不设上限：用户可能一口气滚回好几屏。只要像素对得上就接受，
            // 因为回滚**只移动视图、不贴帧**，即使判断错也不会破坏已拼内容。
            if (newTop < _offset)
            {
                if (rollback is not null) continue;
                if (!VerifyCoverageAcrossBands(prev, cur, p, q, cand.Length, MinBandPass)) continue;
                if (!VerifyByPixels(prev, cur, p, q, cand.Length)) continue;

                rollback = (dy, q, cand.Length);
            }
        }

        // ── 裁决 ──
        //
        // 前进与上翻**在几何上互斥**，不需要再比误差：
        // 前进要求 <c>newTop + h &gt;= _contentH</c>，而上翻要求 <c>newTop &lt; 0</c>；
        // 又因 <c>_contentH &gt;= h</c> 恒成立（首帧就把它设成 h，之后只增不减），
        // <c>newTop &lt; 0</c> 必然推出 <c>newTop + h &lt; h &lt;= _contentH</c>，于是前进条件不成立。
        // 所以「两个方向都算得出来」这种情况在这里根本不存在。任务书里那句
        // 「两方向都算出候选后比误差」对应的是一种要跑两遍序列匹配的实现；
        // 这里用一次 LCS + newTop 分类，已经把两种假设都覆盖了，不必再付第二遍的代价。
        //
        // 真正会冲突的是**上翻 vs 回滚**：同一段像素既可能是画布上方尚未收录的新内容，
        // 也可能是画布里已有的重复段落。这时才需要比误差，且默认偏向回滚。
        // ── v0.5.14：主通道也做子行级细化 ──
        //
        // 行哈希是「按 8 归并的分段均值」，两行内容差 1~2px 时哈希仍然相等，
        // 所以粗定位给出的 dy 常常偏 1~2 行。这在单帧看没问题（像素校验也能过），
        // 但每拼一帧就留下一道 1~2px 的错位接缝，拼到几十帧后就是
        // **肉眼可见的周期性灰线**。
        //
        // 实测（微信长截图 650x943，dy=50）：
        //   灰线精确每 50px 一条，每条是 3 行 (247,222,244)，
        //   27 条横贯全宽 —— 正是「每次拼接都错位 1~2 行」的痕迹。
        //   而同一块原始画面里只有 1 条灰线，证明灰线是拼接产生的。
        //
        // AlignmentRefiner 本来就是为这件事写的（见其类注释），
        // 但此前只有惯性先验与块级兜底调用它，主通道反而没接上。
        // 这里把它接进来：在粗定位 dy 附近 ±2 行找真正误差最小的位移。
        static (int Dy, int StartJ, int Overlap, bool Exact) RefineForward(
            (int Dy, int StartJ, int Overlap)? f, byte[] prev, byte[] cur,
            int w, int ignoreRight, int skipTop)
        {
            var (dy0, sj, ov) = f!.Value;
            var rd = AlignmentRefiner.Refine(prev, cur, w, ignoreRight, dy0, searchRows: 2);
            // 只在细化结果确实更好、且没跑出粗定位邻域时采纳
            if (rd.Dy != dy0 && rd.Error < double.MaxValue)
            {
                // 起点同步平移：dy 变化多少，新帧里的匹配起点就跟着变多少
                var newSj = Math.Max(0, sj + (dy0 - rd.Dy));
                return (rd.Dy, newSj, ov, true);
            }
            return (dy0, sj, ov, true);
        }

        if (forward is { } f) return RefineForward(f, prev, cur, _w, _ignoreRightPixels, skipTop);

        if (upward is { } u2)
        {
            if (rollback is { } r)
            {
                // 「往上翻出新内容」与「回滚到已拼内容里的重复段落」都能解释这一对帧。
                // 这里**默认取回滚**：它不写画布，判错也不丢内容；而上翻判错会
                // 在顶部插一段重复内容，属于不可逆的破坏。只有上翻的解释**明显更好**
                // （误差小出 DirectionAmbiguityMargin 以上）才采用它。
                var errUpward = AlignmentError(prev, cur, u2.Dy);
                var errRollback = AlignmentError(prev, cur, r.Dy);

                if (errUpward < double.MaxValue && errRollback < double.MaxValue
                    && errUpward + DirectionAmbiguityMargin < errRollback)
                {
                    return (u2.Dy, u2.StartJ, u2.Overlap, true);
                }

                return (r.Dy, r.StartJ, r.Overlap, true);
            }

            return (u2.Dy, u2.StartJ, u2.Overlap, true);
        }

        if (rollback is { } rb) return (rb.Dy, rb.StartJ, rb.Overlap, true);

        // ── 增强 2：块级运动估计兜底（二路通道）──
        // 主通道判不出可信运动 → 用块级（二维网格）估计器再判一次。
        // 只有它明确给出「可信 Motion」时才采纳；Indeterminate / NoMotion 一律仍返回 null，
        // 保持「拼不上就明确说拼不上」的既有契约（**绝不能硬拼**）。
        // 这正是本次优化的核心区分：Indeterminate 不等于 NoMotion，更不等于「到底」。
        if (_options.EnableTileFallback)
        {
            var est = TileMotionEstimator.Estimate(
                prev, cur, _w, _ignoreRightPixels, skipTop, _options.TileMotion);

            // 记下来供诊断日志读（Indeterminate 与 NoMotion 在 StitchResult 层都变成 NoOverlap）。
            LastFallbackEstimate = est;

            if (est.Outcome == MotionOutcome.Motion && est.Dy != 0)
            {
                // 块级估计已经是整数行精度，这里再细化一次只为把它锁到「局部最优」，
                // 不再允许挪出 ±3 行（超出就不是这个候选了）。
                // 注意符号：估计器的 dy 与主通道一致（>0 = 内容向上移 = 新帧更靠下）。
                var refined = AlignmentRefiner.Refine(
                    prev, cur, _w, _ignoreRightPixels, est.Dy, searchRows: 3);
                var dy = refined.Dy;

                // 兜底面对的画面本来就没那么「干净」（主通道正是因此在像素校验上否掉的），
                // 所以这里不要求极低的误差，只守住「新帧顶端不能跑到画布外上方」这一关。
                //
                // v0.5.4：上翻要允许 newTop < 0（那正是上翻的定义），但仍然要求
                // 与画布有交集；且必须显式打开反向滚动才允许往顶部插内容。
                var fallbackTop = _offset + dy;
                if (fallbackTop >= 0 || (_options.EnableReverseScroll && fallbackTop + h > 0))
                {
                    var overlapGuess = Math.Max(0, h - Math.Abs(dy));
                    return (dy, skipTop, overlapGuess, false);   // 块级兜底的重叠是推测值，不是实测
                }
            }
        }

        // ── v0.5.5 增强：ORB 特征匹配兜底（对齐 Snow Shot 的主通道）──
        //
        // 行哈希通道在上述所有尝试都失败时才走到这里。它失效的典型场景是
        // 「重复行内容」（等高表格、图标墙）与「淡色/低对比」——整行均值几乎不变，
        // 哈希分不清位移。
        //
        // ORB 用**角点**而不是整行：角点只在有纹理处出现，重复行上不产生稳定角点；
        // 描述子是 256 位二进制指纹，汉明距离对亮度变化不敏感。
        //
        // 必须过三道关才算数（照抄 Snow Shot）：双向互匹配 → 候选打分 → 验收门槛。
        if (_options.EnableOrbFallback && _options.EnableReverseScroll)
        {
            var orbMatch = FindOverlapByOrb(prev, cur, skipTop, skipBottom);
            if (orbMatch is { } om)
            {
                return (om.Dy, skipTop, om.Overlap, false);
            }
        }

        return null;
    }

    /// <summary>
    /// 用 ORB 特征匹配找重叠（v0.5.5，对齐 Snow Shot 的主通道）。
    ///
    /// 完整链路：ORB 特征 → 双向互匹配 → 位移投票 → 候选打分 → 验收。
    ///
    /// 只在行哈希通道全部失败时调用（见 FindOverlap 末尾），所以不会改变
    /// 既有能拼的场景的结果——它只救「行哈希判不出」的那些帧：
    /// 重复行内容（等高表格、图标墙）、淡色低对比、窗口重绘。
    ///
    /// 为什么这条路可能更准：行哈希把整行压成一个指纹，重复行上多条指纹完全相同；
    /// 而 ORB 描述子编码的是**局部纹理**，两个不同位置的角点描述子不同，
    /// 所以它能在重复内容里认出「这块到底是哪一块」。
    /// </summary>
    /// <returns>(dy, 重叠行数) 或 null。</returns>
    private (int Dy, int Overlap)? FindOverlapByOrb(
        byte[] prev, byte[] cur, int skipTop, int skipBottom)
    {
        var h = _frameH;
        if (h <= 0 || _w <= 0) return null;

        try
        {
            // 两帧各提一次特征。特征提取是重活，但只在行哈希全败时才跑到这里，
            // 不会成为常态开销。
            var refFeatures = OrbFeatures.Detect(prev, _w, h, _options.OrbMaxFeatures);
            var incFeatures = OrbFeatures.Detect(cur, _w, h, _options.OrbMaxFeatures);

            // 特征太少说明画面缺纹理（纯色/渐变），ORB 无从判断，交给上层报 NoOverlap
            if (refFeatures.Count < OrbMinFeatures || incFeatures.Count < OrbMinFeatures)
            {
                return null;
            }

            var layout = TileLayout.Create(_w, h, _options.OrbTileSize, _ignoreRightPixels);
            if (layout.Count == 0) return null;

            var observations = OrbMatcher.Match(refFeatures, incFeatures, layout);
            if (observations.Count == 0) return null;

            // 位移上限照抄 Snow Shot：不能超过视口高度的 max_motion_ratio（默认 0.6）
            var maxOffset = (int)(h * _options.OrbMaxMotionRatio);
            var candidates = OrbMatcher.CandidateOffsets(observations, maxOffset);
            if (candidates.Count == 0) return null;

            // 转成打分器要的格式（两边的 Observation 语义一致，只是字段名不同）
            var scoring = new MatchObservation[observations.Count];
            for (var i = 0; i < observations.Count; i++)
            {
                var o = observations[i];
                scoring[i] = new MatchObservation(o.Offset, o.Weight, o.TileIndex);
            }

            // 零位移的对齐误差，作为「这个位移有没有改善」的基准
            var zeroMap = SimilarityMap.Between(
                prev, cur, _w, h, _options.OrbTileSize, 0, _ignoreRightPixels);
            var zeroError = 1f - SimilarityMap.Mean(zeroMap);

            // 逐个候选打分，取最高分；同时记录次高分用于算 margin
            CandidateScorer.Result? best = null;
            var bestScore = -1f;
            var secondScore = -1f;

            foreach (var candidate in candidates)
            {
                var map = SimilarityMap.Between(
                    prev, cur, _w, h, _options.OrbTileSize, candidate.Offset, _ignoreRightPixels);
                var candidateError = 1f - SimilarityMap.Mean(map);

                var scored = CandidateScorer.Score(
                    candidate.Offset, scoring, layout.Count, zeroError, candidateError);

                if (scored.Score > bestScore)
                {
                    secondScore = bestScore;
                    bestScore = scored.Score;
                    best = scored;
                }
                else if (scored.Score > secondScore)
                {
                    secondScore = scored.Score;
                }
            }

            if (best is not { } result) return null;

            // 判成「没滚动」就该让上层按 NoOverlap 处理，
            // 而不是在这里编一个 0 位移（会让画面重复拼接）
            if (result.Offset == 0) return null;

            // margin：最佳候选比次佳好多少。只有一个候选时无从比较，给满分
            var margin = secondScore < 0 || bestScore <= float.Epsilon
                ? 1f
                : Math.Clamp((bestScore - secondScore) / bestScore, 0, 1);

            var confidence = CandidateScorer.Confidence(result, margin);
            if (!CandidateScorer.IsAccepted(result, confidence, (float)_options.OrbMinConfidence))
            {
                return null;
            }

            // 重叠行数：两帧在给定位移下的公共部分（扣掉顶/底固定区）
            var overlap = Math.Max(0, h - Math.Abs(result.Offset) - skipTop - skipBottom);
            if (overlap < MinMatchableRows) return null;


            return (result.Offset, overlap);
        }
        catch (Exception)
        {
            // ORB 兜底失败不能影响主流程——它本来就是最后的尝试
            return null;
        }
    }

    /// <summary>ORB 兜底要求的最少特征数。</summary>
    private const int OrbMinFeatures = 8;

    /// <summary>
    /// 某个**整数位移**下的帧级平均像素误差（只取绿通道，近似亮度）。
    ///
    /// 为什么不用 <see cref="VerifyByPixels"/> 的本地重叠区误差做方向裁决：
    /// 两个方向候选的重叠长度与区间本来就不同，拿不同区间的平均差互相比是拿苹果比橘子；
    /// 而帧级误差在**同一个整帧映射**下测量，两个方向可以直接比。
    ///
    /// 复用 <see cref="AlignmentRefiner.Refine"/>（searchRows=0 即只在给定位移上求误差），
    /// 不另写一套采样逻辑——两处口径不一致会让阈值永远调不准。
    /// </summary>
    private double AlignmentError(byte[] prev, byte[] cur, int dy)
    {
        var r = AlignmentRefiner.Refine(prev, cur, _w, _ignoreRightPixels, dy, searchRows: 0);
        return r.Error;
    }

    /// <summary>惯性先验短路的最大平均误差：超过就认为这一轮变了，老实走主通道。</summary>
    private const double InertialPriorMaxError = 6.0;

    /// <summary>
    /// 惯性先验允许的位移偏差（行）。短路命中的 dy 与上一轮 LastDy 相差超过它就放弃短路。
    /// 惯性先验的语义是「这次大概还滚了差不多远」；偏差太大说明不是稳态滚动，
    /// 交给主通道重新判更安全。取 6 行：够容纳滚轮标定的微小抖动，又挡得住「静止被当成前进」。
    /// </summary>
    private const int InertiaToleranceRows = 6;

    /// <summary>
    /// 惯性先验必须比「不动」这个解释**明显更好**，才允许短路。
    ///
    /// 为什么需要它：`Error &lt; 6.0` 这条判据隐含假设「误差小 ⇒ 不太可能是巧合」，
    /// 但在重复行/周期内容上误差**恒为 0**。若不比较「dy=0 是否也一样好」，
    /// 静止画面会被当成「又滚了一个 LastDy」。取 1.0：要求先验解释至少比不动好 1 级灰度。
    /// </summary>
    private const double InertiaAmbiguityMargin = 1.0;

    /// <summary>
    /// 重叠至少要占上一帧可用行数的这个比例（v0.5.10 从 0.35 降到 0.12）。
    ///
    /// **这个常量原来是一道人为的能力上限**。实测（逐像素验证，帧高 400、真实窗口内容）：
    /// <code>
    /// 重叠 35% -> 逐像素完全一致 ✓
    /// 重叠 30% -> 只拼上 1 帧，之后全部 NoOverlap ✗
    /// 重叠 25% / 20% / 12% -> 全失败 ✗
    /// </code>
    /// 失败边界精确落在 35%，正好等于原值 —— 说明算法本身**能**匹配，
    /// 只是被这条覆盖率门槛提前否决了。
    ///
    /// 为什么要降：用户滚得快时（或者自动滚动步长大时）重叠就是会小。
    /// QQ/微信在 10% 重叠下也能拼上，35% 的门槛让「快速滚动」变成必然失败。
    ///
    /// **降门槛的安全性由另外三道检查兜住**，它们才是防止误匹配的真正防线：
    /// 1. <see cref="VerifyCoverageAcrossBands"/>：重叠区必须**纵向分散**地一致
    ///    （防止重复内容只在一处撞上）
    /// 2. <see cref="VerifyByPixels"/>：逐像素误差必须在
    ///    <see cref="MaxPixelError"/> 之内
    /// 3. 候选按长度降序、且「贴完不能让图变短」的多候选纠错
    ///
    /// 取 0.12：与 Snow Shot 的 <c>min_overlap</c> 量级一致，
    /// 同时保证 <see cref="MinMatchableRows"/>（16 行）在常见帧高下仍能满足。
    /// </summary>
    private const double MinInlierShare = 0.12;

    /// <summary>空间分散校验：分几段检查、至少几段要通过。</summary>
    private const int BandCount = 4;
    private const int MinBandPass = 3;

    /// <summary>
    /// 把重叠区沿纵向切成若干段，逐段核对「prev 与 cur 对应行是否一致」。
    ///
    /// 为什么需要它：重复内容（空白行、重复的列表项）会让某一处看起来匹配得很好，
    /// 但那种匹配**只集中在局部**。真实滚动时整段重叠区都应当一致。
    /// snow-apps 用「inlier_tiles ≥ 4」表达同一件事。
    /// </summary>
    private bool VerifyCoverageAcrossBands(byte[] prev, byte[] cur, int p, int q, int len, int minPass)
    {
        if (len < BandCount) return false;

        var bandLen = len / BandCount;
        var passed = 0;

        for (var band = 0; band < BandCount; band++)
        {
            var start = band * bandLen;
            var count = Math.Min(bandLen, len - start);
            if (count <= 0) break;

            // 每段抽 6 行，逐行比对整行的分段哈希。
            var rows = Math.Min(6, count);
            var ok = 0;
            for (var r = 0; r < rows; r++)
            {
                var rowInBand = start + (rows == 1 ? 0 : r * (count - 1) / (rows - 1));
                var prevRow = p + rowInBand;
                var curRow = q + rowInBand;
                if (prevRow >= _frameH || curRow >= _frameH) break;

                var prevHash = RowHash.RowSegmentHash(
                    new ReadOnlySpan<byte>(prev, prevRow * _w * 4, _w * 4), _w - _ignoreRightPixels);
                var curHash = RowHash.RowSegmentHash(
                    new ReadOnlySpan<byte>(cur, curRow * _w * 4, _w * 4), _w - _ignoreRightPixels);

                if (prevHash == curHash) ok++;
            }

            if (ok >= rows - 1) passed++;   // 允许该段有 1 行误差（重绘）
        }

        return passed >= minPass;
    }

    /// <summary>
    /// 像素级校验：比较 prev[p..p+len) 与 cur[q..q+len) 的逐像素差异。
    /// 只抽样（每 8 行取一行、每 16 像素取一点），够判断又足够快。
    /// </summary>
    private bool VerifyByPixels(byte[] prev, byte[] cur, int p, int q, int len)
    {
        var w = _w;
        if (len <= 0) return false;
        if (p < 0 || q < 0) return false;

        // 只比较**有效宽度**：右侧滚动条每帧都在变，把它算进像素校验会让真实匹配被否掉。
        // （与主匹配通道的 _ignoreRightPixels 保持同一口径。）
        var usableWidth = Math.Max(1, w - _ignoreRightPixels);

        // 抽样行数至少 4 行，才能挡住"只对上一两行"的假候选。
        var rowStep = Math.Max(1, len / 12);
        var colStep = 16;

        long totalDiff = 0;
        long totalSamples = 0;

        for (var k = 0; k < len; k += rowStep)
        {
            var prevRow = (p + k) * w * 4;
            var curRow = (q + k) * w * 4;
            if (prevRow + w * 4 > prev.Length || curRow + w * 4 > cur.Length) break;

            for (var x = 0; x < usableWidth; x += colStep)
            {
                var i = prevRow + x * 4;
                var j = curRow + x * 4;
                // 用绿色通道近似亮度，足够判断"是不是同一行内容"。
                totalDiff += Math.Abs(prev[i + 1] - cur[j + 1]);
                totalSamples++;
            }
        }

        if (totalSamples == 0) return false;

        // 平均差 < MaxPixelError 级（0~255）算同一内容。真实重绘造成的差异通常在个位数。
        return totalDiff / (double)totalSamples < MaxPixelError;
    }

    private void EnsureCapacity(int rows)
    {
        if (rows <= _canvasRows) return;

        var newRows = Math.Max(rows, Math.Max(64, _canvasRows * 2));
        var newBuf = new byte[newRows * _w * 4];
        if (_canvas.Length > 0)
        {
            Buffer.BlockCopy(_canvas, 0, newBuf, 0, _canvasRows * _w * 4);
        }
        _canvas = newBuf;
        _canvasRows = newRows;
    }
}
