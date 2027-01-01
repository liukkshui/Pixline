using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Media.Imaging;
using Sillshot.Core.Storage;

namespace Sillshot.Core;

public sealed class ShotStore
{
    private const int UndoDepth = 10;

    private readonly List<Shot> _shots = new();
    private readonly Stack<Shot> _undo = new();
    private readonly ReadOnlyCollection<Shot> _readOnlyShots;
    private int _maxShots;
    private TimeSpan _ttl;
    private readonly long _budget;
    private readonly IClock _clock;
    private readonly MediaAssetManager? _assetManager;
    private long _bytes;
    private long _seq;
    private double _nextSortOrder = 1.0;

    /// <summary>晾衣绳横向有序槽位（独立条目或有效叠放组），供 UI 布局与拖拽排序共用唯一真源。</summary>
    public readonly record struct OrderedSlot(
        Guid? ShotId,
        Guid? GroupId,
        bool Pinned,
        double SortOrder,
        IReadOnlyList<Shot> Members);

    public event EventHandler? Changed;

    /// <summary>
    /// 绳上最多保留的截图数。运行时可改（设置窗「队列上限」音箱生效）：
    /// 改小会当场淘汰到新上限，并触发一次 Changed 让条子刷新。
    /// </summary>
    public int MaxShots
    {
        get => _maxShots;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            if (value == _maxShots) return;
            _maxShots = value;
            // 改小上线：当场把超出的旧图淘汰掉；无论淘汰与否都通知观察者刷新。
            Trim();
            Raise();
        }
    }

    /// <summary>
    /// 截图自动清理时限；0 = 永不过期。运行时可改：设置新值后立即按新时限清一次在线，
    /// 并把结果通知观察者。
    /// </summary>
    public TimeSpan Ttl
    {
        get => _ttl;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
            if (value == _ttl) return;
            _ttl = value;
            // 设置 0 = 改为永不过期，不需清理；改小则会当场清掉已超龄的。无论是否清到都通知。
            SweepCore();
            Raise();
        }
    }

    public ShotStore(int maxShots = 100, TimeSpan ttl = default, long memoryBudgetBytes = long.MaxValue, IClock clock = null!, MediaAssetManager? assetManager = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxShots, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(ttl, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfNegative(memoryBudgetBytes);
        ArgumentNullException.ThrowIfNull(clock);

        _maxShots = maxShots;
        _ttl = ttl;
        _budget = memoryBudgetBytes;
        _clock = clock;
        _assetManager = assetManager;
        _readOnlyShots = _shots.AsReadOnly();
    }

    // 只读视图，调用方不能绕过事件/不变式直接改列表。
    public IReadOnlyList<Shot> Shots => _readOnlyShots;

    public Shot Add(BitmapSource image)
    {
        // 冻结图才能安全地跨线程/在渲染线程上使用；这里提前炸，比在 PegView 里炸更容易定位。
        Debug.Assert(image.IsFrozen, "ShotStore.Add 只接受冻结的 BitmapSource");
        if (_assetManager is not null)
        {
            var asset = _assetManager.RegisterImage(image);
            return AddAsset(asset);
        }

        var before = _shots.ToArray();
        var shot = new Shot { Image = image, CreatedAt = _clock.Now, Seq = ++_seq, SortOrder = _nextSortOrder++ };
        _shots.Add(shot);
        _bytes += shot.ApproxBytes;
        Trim();
        // 新截图可能被预算/上限当场淘汰；只有集合真的变了才通知观察者。
        if (!_shots.SequenceEqual(before)) Raise();
        return shot;
    }

    /// <summary>直接挂入统一媒体资产句柄（避免重复注册/落盘）。</summary>
    public Shot AddAsset(ImageAssetHandle asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        asset.Retain();

        var before = _shots.ToArray();
        var shot = new Shot { Image = null!, CreatedAt = _clock.Now, Seq = ++_seq, SortOrder = _nextSortOrder++ };
        shot.SwapAssetInternal(asset);
        _shots.Add(shot);
        _bytes += shot.ApproxBytes;
        Trim();
        if (!_shots.SequenceEqual(before)) Raise();
        return shot;
    }

    /// <summary>
    /// 入队一条文本卡片（Kind=Text，Image 为 null）。与 Add 共享同一队列、上限与内存预算；
    /// 文本条目不占像素预算（ApproxBytes=0），仍受 MaxShots 上限约束。
    /// 若未指定 noteColorKey，则自动从六种柔和配色中选择且避开相邻重复色。
    /// </summary>
    public Shot AddText(string text, string? noteColorKey = null, bool manualColor = false)
    {
        var resolvedColor = !string.IsNullOrWhiteSpace(noteColorKey)
            ? NotePalette.NormalizeKey(noteColorKey)
            : NotePalette.PickAutoColor(_shots.Where(s => s.Kind == ShotKind.Text).Select(s => s.NoteColorKey).ToList());
        var shot = new Shot
        {
            Kind = ShotKind.Text,
            Text = text,
            NoteColorKey = resolvedColor,
            NoteColorManual = manualColor,
            CreatedAt = _clock.Now,
            Seq = ++_seq,
            SortOrder = _nextSortOrder++,
            Image = null!,
        };
        _shots.Add(shot);
        Trim();
        Raise();
        return shot;
    }

    /// <summary>手动更改某张便笺的配色（优先级高于自动配色）。</summary>
    public bool SetNoteColor(Guid id, string colorKey)
    {
        var shot = _shots.FirstOrDefault(s => s.Id == id && s.Kind == ShotKind.Text);
        if (shot is null) return false;
        var normalized = NotePalette.NormalizeKey(colorKey);
        if (string.Equals(shot.NoteColorKey, normalized, StringComparison.Ordinal) && shot.NoteColorManual)
            return true;
        shot.NoteColorKey = normalized;
        shot.NoteColorManual = true;
        Raise();
        return true;
    }

    /// <summary>就地更新便笺文字并保留原颜色与位置。</summary>
    public bool ReplaceText(Guid id, string newText)
    {
        var shot = _shots.FirstOrDefault(s => s.Id == id && s.Kind == ShotKind.Text);
        if (shot is null) return false;
        shot.SwapTextInternal(newText);
        shot.TempPath = null;
        Raise();
        return true;
    }

    /// <summary>
    /// 清空全部条目（含钉住）与撤销栈。用于「关机清空」/「每 12 小时全清」。空时空操作不通知。
    /// </summary>
    public void RemoveAll()
    {
        if (_shots.Count == 0 && _undo.Count == 0) return;
        foreach (var s in _shots) s.Asset?.Release();
        foreach (var s in _undo) ReleaseUndo(s);
        _shots.Clear();
        _undo.Clear();
        _bytes = 0;
        Raise();
    }

    public bool Remove(Guid id)
    {
        var shot = _shots.FirstOrDefault(s => s.Id == id);
        if (shot is null) return false;

        var groupId = shot.GroupId;
        _shots.Remove(shot);
        _bytes -= shot.ApproxBytes;
        _undo.Push(shot);
        while (_undo.Count > UndoDepth)
        {
            var dropped = _undo.PopBottom();
            if (dropped is not null) ReleaseUndo(dropped);
        }

        if (groupId is { } gid)
        {
            var rest = _shots.Where(s => s.GroupId == gid).OrderBy(s => s.GroupOrder).ToList();
            if (rest.Count < 2)
            {
                // 组剩不到 2 张：自动解散，连同被删条目的 GroupId 也清掉，避免 Undo 后变成单张孤立组。
                shot.GroupId = null;
                shot.GroupOrder = 0;
                foreach (var s in rest)
                {
                    s.GroupId = null;
                    s.GroupOrder = 0;
                }
            }
            else
            {
                for (var i = 0; i < rest.Count; i++) rest[i].GroupOrder = i;
            }
        }

        Raise();
        return true;
    }

    /// <summary>
    /// 是否还有可撤销的移除。条子右端的 ↺ 按钮与托盘菜单靠它决定显示/可用，
    /// 不能再靠“试一次 Undo 看返回值”——那会把撤销栈白白弹掉。
    /// </summary>
    public bool CanUndo => _undo.Count > 0;

    // 一次批量删除只占一个撤销槽；标记项和其余成员共同持有原来的资产引用。
    private readonly Dictionary<Guid, (Shot[] Removed, ShotStructureSnapshot[] Survivors)> _batchUndo = new();

    private void ReleaseUndo(Shot marker)
    {
        if (_batchUndo.Remove(marker.Id, out var batch))
        {
            foreach (var shot in batch.Removed) shot.Asset?.Release();
        }
        else marker.Asset?.Release();
    }

    private int RestoreBatch(Shot marker)
    {
        var batch = _batchUndo[marker.Id];
        _batchUndo.Remove(marker.Id);
        _undo.Pop();
        foreach (var prev in batch.Survivors)
        {
            var item = _shots.FirstOrDefault(x => x.Id == prev.ShotId);
            if (item is null || (item.GroupId != null && item.GroupId != prev.GroupId)) continue;
            item.GroupId = prev.GroupId;
            item.GroupOrder = prev.GroupOrder;
        }
        foreach (var item in batch.Removed)
        {
            _shots.Insert(InsertIndexFor(item), item);
            _bytes += item.ApproxBytes;
        }
        Trim();
        foreach (var gid in batch.Removed.Select(x => x.GroupId).OfType<Guid>().Distinct())
        {
            var members = _shots.Where(x => x.GroupId == gid).OrderBy(x => x.GroupOrder).ToArray();
            for (int i = 0; i < members.Length; i++)
            {
                if (members.Length == 1) members[i].GroupId = null;
                members[i].GroupOrder = i;
            }
        }
        var count = batch.Removed.Count(_shots.Contains);
        Raise();
        return count;
    }

    public bool Undo()
    {
        if (_undo.Count == 0) return false;
        if (_batchUndo.ContainsKey(_undo.Peek().Id)) return RestoreBatch(_undo.Peek()) > 0;

        var before = _shots.ToArray();
        var shot = _undo.Pop();
        _shots.Insert(InsertIndexFor(shot), shot);
        _bytes += shot.ApproxBytes;
        Trim();
        if (!_shots.SequenceEqual(before)) Raise();
        // 诚实回报：恢复后又被 Trim 挤掉时返回 false，调用方不能当成撤销成功。
        return _shots.Contains(shot);
    }

    /// <summary>
    /// 移除整组的撤销恢复（v1.2.5）：把撤销栈顶**连续的同组条目**一次弹回并重建组关系。
    /// 普通单张撤销仍走 <see cref="Undo"/>。返回恢复的成员数（0 = 无组可恢复）。
    /// </summary>
    public int UndoGroup()
    {
        if (_undo.Count == 0) return 0;
        if (_batchUndo.ContainsKey(_undo.Peek().Id)) return RestoreBatch(_undo.Peek());
        var gid = _undo.Peek().GroupId;
        if (gid is null) return 0;

        var restored = 0;
        while (_undo.Count > 0 && !_batchUndo.ContainsKey(_undo.Peek().Id) && _undo.Peek().GroupId == gid)
        {
            var shot = _undo.Pop();
            _shots.Insert(InsertIndexFor(shot), shot);
            _bytes += shot.ApproxBytes;
            restored++;
        }

        if (restored > 0)
        {
            InvalidateGroupIndex();
            Raise();
        }
        return restored;
    }

    public void SetPinned(Guid id, bool pinned)
    {
        var shot = _shots.FirstOrDefault(s => s.Id == id);
        if (shot is null || shot.Pinned == pinned) return;

        shot.Pinned = pinned;
        Trim();
        Raise();
    }

    /// <summary>
    /// 就地替换某张图的位图（v0.3.5「编辑标注」用）。
    /// 保持 id / 创建时间 / 队龄 / 钉住状态不变 —— 用户看到的是「这张图变了」，不是「多了一张」。
    /// 文本便笺没有位图，替换无意义，返回 false。
    /// </summary>
    public bool ReplaceImage(Guid id, BitmapSource image)
    {
        Debug.Assert(image is null || image.IsFrozen, "ShotStore.ReplaceImage 只接受冻结的 BitmapSource");

        var shot = _shots.FirstOrDefault(s => s.Id == id);
        if (shot is null || shot.Kind != ShotKind.Image || image is null) return false;

        if (_assetManager is not null)
        {
            var nextAsset = _assetManager.RegisterImage(image, MediaKind.EditedImage);
            return ReplaceAsset(id, nextAsset);
        }

        // 内存记账要按新尺寸调整，否则换大图后预算会少算、换小图会多算。
        _bytes -= shot.ApproxBytes;
        shot.Asset?.Release();
        shot.SwapImageInternal(image);
        shot.IsEdited = true;
        _bytes += shot.ApproxBytes;

        Trim();
        Raise();
        return true;
    }

    /// <summary>就地替换某张图的统一媒体资产句柄（保留 id/时间/钉住状态）。</summary>
    public bool ReplaceAsset(Guid id, ImageAssetHandle asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        var shot = _shots.FirstOrDefault(s => s.Id == id);
        if (shot is null || shot.Kind != ShotKind.Image) return false;

        asset.Retain();
        var oldAsset = shot.Asset;
        _bytes -= shot.ApproxBytes;
        shot.SwapAssetInternal(asset);
        shot.IsEdited = true;
        _bytes += shot.ApproxBytes;
        oldAsset?.Release();

        Trim();
        Raise();
        return true;
    }

    public void Sweep()
    {
        if (SweepCore()) Raise();
    }

    // 按当前 _ttl 清掉所有已超龄的未钉图；返回是否有删除。TTL 0 = 永不过期。
    private bool SweepCore()
    {
        if (_ttl <= TimeSpan.Zero) return false;

        var cutoff = _clock.Now - _ttl;
        var removed = false;
        for (var i = _shots.Count - 1; i >= 0; i--)
        {
            var shot = _shots[i];
            if (shot.Pinned || shot.GroupId.HasValue || shot.CreatedAt >= cutoff) continue;
            _shots.RemoveAt(i);
            _bytes -= shot.ApproxBytes;
            shot.Asset?.Release();
            removed = true;
        }

        return removed;
    }

    // 按 (CreatedAt, 入队序号) 找插入点：撤销要让截图回到真实队龄，而不是变成最新的一张。
    private int InsertIndexFor(Shot shot)
    {
        for (var i = 0; i < _shots.Count; i++)
        {
            var other = _shots[i];
            if (other.CreatedAt > shot.CreatedAt) return i;
            if (other.CreatedAt == shot.CreatedAt && other.Seq > shot.Seq) return i;
        }

        return _shots.Count;
    }

    private void Trim()
    {
        while (_shots.Count > _maxShots && EvictOldestUnpinned()) { }
        while (_bytes > _budget && EvictOldestUnpinned()) { }
    }

    private bool EvictOldestUnpinned()
    {
        var victim = _shots.FirstOrDefault(s => !s.Pinned && !s.GroupId.HasValue);
        if (victim is null) return false;
        _shots.Remove(victim);
        _bytes -= victim.ApproxBytes;
        victim.Asset?.Release();
        return true;
    }

    // ---------------- v1.2.5 批量叠放 ----------------

    /// <summary>
    /// 叠放组索引：GroupId → 组成员（按 GroupOrder 升序）。
    /// 随每次 Changed 事件失效重建，调用方用 <see cref="GetGroup"/> 即取即用。
    /// </summary>
    private IReadOnlyDictionary<Guid, List<Shot>>? _groupIndex;
    private Dictionary<Guid, Shot>? _idIndex;

    /// <summary>O(1) 按稳定 ID 查找条目（惰性建索引，随任意变更自动失效，消除高频 O(N²) 扫描）。</summary>
    public Shot? FindById(Guid id)
    {
        if (_idIndex is null)
        {
            var map = new Dictionary<Guid, Shot>(_shots.Count);
            for (var i = 0; i < _shots.Count; i++)
                map[_shots[i].Id] = _shots[i];
            _idIndex = map;
        }
        return _idIndex.TryGetValue(id, out var shot) ? shot : null;
    }

    /// <summary>组数量（绳上同时存在几个叠放位）。</summary>
    public int GroupCount
    {
        get { EnsureGroupIndex(); return _groupIndex!.Count; }
    }

    /// <summary>取一个组的成员（按组序升序）；组不存在或已散时返回空列表。</summary>
    public IReadOnlyList<Shot> GetGroup(Guid groupId)
    {
        EnsureGroupIndex();
        return _groupIndex!.TryGetValue(groupId, out var list) ? list : Array.Empty<Shot>();
    }

    /// <summary>组是否仍有效（成员 ≥2 且同类型）。</summary>
    public bool IsGroupAlive(Guid groupId) => GetGroup(groupId).Count >= 2;

    private void EnsureGroupIndex()
    {
        if (_groupIndex is not null) return;
        var index = new Dictionary<Guid, List<Shot>>();
        foreach (var shot in _shots)
        {
            if (shot.GroupId is not { } gid) continue;
            if (!index.TryGetValue(gid, out var list))
                index[gid] = list = new List<Shot>();
            list.Add(shot);
        }
        // 组序排序：GroupOrder 升序（0 = 组顶）。
        foreach (var list in index.Values) list.Sort((a, b) => a.GroupOrder - b.GroupOrder);
        _groupIndex = index;
    }

    /// <summary>
    /// 把一组条目叠成一个组（v1.2.5）。ids 按用户点选顺序传入：**最早点选的排组顶**。
    ///
    /// 校验（类型隔离硬约束）：
    /// - 有效成员 < 2 → 返回 null（UI 层已拦，这里兜底）；
    /// - Kind 混杂 → <see cref="ArgumentException"/>（防御性，UI 层已拦截不应触达）。
    /// 组内条目由 GroupId 单独保护，不覆盖个人钉住状态。
    /// 失效 id（已被淘汰）自动跳过并按实际成员重算。
    /// </summary>
    public Guid? Stack(IEnumerable<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);

        var members = new List<Shot>();
        foreach (var id in ids)
        {
            var shot = _shots.FirstOrDefault(s => s.Id == id);
            // 去重：调用方可能把同一个 id 传两次（拖入成组时"先摘旧组再新建组"就可能撞上），
            // 不去重会造出一个只有 1 个真实成员的组，后续 DetachMember 的 ≥2 判定全部失真。
            if (shot is not null && !members.Contains(shot)) members.Add(shot);
        }

        if (members.Count < 2) return null;
        var kind = members[0].Kind;
        if (members.Any(m => m.Kind != kind))
            throw new ArgumentException("图片与便笺不能混叠（Stack 只接受同类型条目）", nameof(ids));

        var groupId = Guid.NewGuid();
        for (var i = 0; i < members.Count; i++)
        {
            members[i].GroupId = groupId;
            members[i].GroupOrder = i;          // 点选顺序 = 组序，最早点选在顶
        }
        InvalidateGroupIndex();
        Raise();
        LogStack($"stacked groupId={groupId} kind={kind} n={members.Count}");
        return groupId;
    }

    /// <summary>
    /// 拆开一个组：全部成员解组回独立条目，按各自 CreatedAt 时间序自然归位。
    /// 解组解除组保护，保留每张图自己的钉住状态。
    /// 返回实际解除的成员数。
    /// </summary>
    public int Unstack(Guid groupId)
    {
        var members = GetGroup(groupId);
        var n = 0;
        foreach (var shot in members)
        {
            shot.GroupId = null;
            shot.GroupOrder = 0;
            n++;
        }
        if (n > 0)
        {
            InvalidateGroupIndex();
            Raise();
            LogStack($"unstacked groupId={groupId} n={n}");
        }
        return n;
    }

    /// <summary>
    /// 移除整组：成员逐个按"单张移除"语义进撤销栈——撤销时按 (CreatedAt, Seq) 逆序
    /// 弹回并**自动重组**（撤销粒度 = 组：一次 Ctrl+Z 恢复整摞牌）。
    /// 返回是否真的移除了任何东西。
    /// </summary>
    public bool RemoveGroup(Guid groupId)
    {
        var members = GetGroup(groupId);
        if (members.Count == 0) return false;

        // 逆序弹栈前先记撤销顺序：Undo() 是逐张弹的，栈是 LIFO——
        // 想让"最早点选的最后弹回"（保证组序还原），就按组序**正序**压栈。
        var before = _shots.ToArray();
        foreach (var shot in members)
        {
            _shots.Remove(shot);
            _bytes -= shot.ApproxBytes;
            _undo.Push(shot);
            while (_undo.Count > UndoDepth)
            {
                var dropped = _undo.PopBottom();
                if (dropped is not null) ReleaseUndo(dropped);
            }
        }
        InvalidateGroupIndex();
        if (!_shots.SequenceEqual(before)) Raise();
        LogStack($"removed group groupId={groupId} n={members.Count} undoDepth={_undo.Count}");
        return true;
    }

    /// <summary>
    /// 把一个成员从组里摘出来（v1.2.6）：被拖走的单张恢复成独立条目。
    /// 剩余成员重排 <see cref="Shot.GroupOrder"/>（0 = 组顶）；剩 1 张时整组自动解散，
    /// 不留"单张假组"。返回组是否仍然有效（≥2 张）。
    /// </summary>
    public bool DetachMember(Guid groupId, Guid shotId)
    {
        var members = GetGroup(groupId);
        var target = members.FirstOrDefault(s => s.Id == shotId);
        if (target is null) return IsGroupAlive(groupId);

        target.GroupId = null;
        target.GroupOrder = 0;

        var rest = members.Where(s => s.Id != shotId).ToList();
        if (rest.Count < 2)
        {
            foreach (var shot in rest)
            {
                shot.GroupId = null;
                shot.GroupOrder = 0;
            }
            InvalidateGroupIndex();
            Raise();
            LogStack($"detach member dissolved groupId={groupId} shot={shotId} rest={rest.Count}");
            return false;
        }

        for (var i = 0; i < rest.Count; i++) rest[i].GroupOrder = i;
        InvalidateGroupIndex();
        Raise();
        LogStack($"detach member groupId={groupId} shot={shotId} rest={rest.Count}");
        return true;
    }

    /// <summary>
    /// 按「钉住区在前、同分区内按手动 SortOrder 升序」返回晾衣绳当前横向槽位序列。
    /// 自动清理成员不足 2 张的孤立组标记，保证独立卡片与有效图集不重不漏。
    /// </summary>
    public IReadOnlyList<OrderedSlot> GetOrderedSlots()
    {
        EnsureGroupIndex();

        var aliveGroups = new List<(Guid GroupId, List<Shot> Members, bool AnyPinned, double AnchorOrder)>();
        var aliveGroupIds = new HashSet<Guid>();
        foreach (var (gid, members) in _groupIndex!)
        {
            if (members.Count < 2) continue;
            aliveGroupIds.Add(gid);
            aliveGroups.Add((gid, members, members.Any(m => m.Pinned), members.Min(m => m.SortOrder)));
        }

        // 清理成员 < 2 的残余组号，防止单张孤立消失
        foreach (var s in _shots)
        {
            if (s.GroupId is { } gid && !aliveGroupIds.Contains(gid))
            {
                s.GroupId = null;
                s.GroupOrder = 0;
            }
        }

        var slots = new List<OrderedSlot>(_shots.Count);
        foreach (var s in _shots)
        {
            if (s.GroupId is not null) continue;
            slots.Add(new OrderedSlot(s.Id, null, s.Pinned, s.SortOrder, [s]));
        }
        foreach (var g in aliveGroups)
        {
            slots.Add(new OrderedSlot(null, g.GroupId, g.AnyPinned, g.AnchorOrder, g.Members));
        }

        slots.Sort((a, b) =>
        {
            int pinCmp = b.Pinned.CompareTo(a.Pinned);
            if (pinCmp != 0) return pinCmp;
            int orderCmp = a.SortOrder.CompareTo(b.SortOrder);
            if (orderCmp != 0) return orderCmp;
            return a.Members[0].Seq.CompareTo(b.Members[0].Seq);
        });
        return slots;
    }

    /// <summary>
    /// 正式提交一次横向手动排序（仅允许在同一钉住分区内移动，严禁擅自修改 Pinned 状态）。
    /// 重新分配分区内 SortOrder，使后续新增截图、编辑、刷新、收起重开或 DPI 切换均保持用户手动顺序。
    /// </summary>
    public bool ReorderSlot(Guid? shotId, Guid? groupId, int targetVisualIndex)
    {
        if (shotId is null && groupId is null) return false;
        var slots = GetOrderedSlots().ToList();
        int fromIdx = slots.FindIndex(s =>
            (shotId is not null && s.ShotId == shotId) ||
            (groupId is not null && s.GroupId == groupId));
        if (fromIdx < 0) return false;

        var moving = slots[fromIdx];

        // 计算同钉住分区范围 [partStart, partEnd]
        int partStart = moving.Pinned ? 0 : slots.FindIndex(s => !s.Pinned);
        if (partStart < 0) partStart = 0;
        int partEnd = moving.Pinned ? slots.FindLastIndex(s => s.Pinned) : slots.Count - 1;
        if (partEnd < partStart) return false;

        int clampedTarget = Math.Clamp(targetVisualIndex, partStart, partEnd);
        if (clampedTarget == fromIdx) return false;

        slots.RemoveAt(fromIdx);
        slots.Insert(clampedTarget, moving);

        // 在保持新条目仍获得更高 _nextSortOrder 的前提下，为当前全量槽位重编单调递增 SortOrder
        double cursor = 1.0;
        foreach (var slot in slots)
        {
            foreach (var m in slot.Members)
                m.SortOrder = cursor;
            cursor += 1.0;
        }
        if (cursor > _nextSortOrder) _nextSortOrder = cursor;

        Raise();
        return true;
    }

    /// <summary>
    /// 拖拽叠放（支持单图+单图、图+长图、图+宽图、图+便笺、便笺+便笺、单卡+已有图集）。
    /// 不修改各成员原有钉住状态，不产生重复成员或嵌套图集，并保留目标位置的手动排序权重。
    /// </summary>
    public Guid? StackByDrag(Guid sourceShotId, Guid? targetShotId, Guid? targetGroupId)
    {
        var source = _shots.FirstOrDefault(s => s.Id == sourceShotId);
        if (source is null) return null;

        // 禁止自己叠自己或把图集成员叠到自身所属图集
        if (targetShotId == sourceShotId) return null;
        if (targetGroupId is { } tgid && source.GroupId == tgid) return null;

        Guid? oldGroupId = source.GroupId;

        if (targetGroupId is { } existingGroupId)
        {
            var groupMembers = GetGroup(existingGroupId).ToList();
            if (groupMembers.Count < 2) return null;
            if (groupMembers.Any(m => m.Id == sourceShotId)) return existingGroupId;

            if (oldGroupId is { } ogid)
                DetachMemberCore(ogid, sourceShotId);

            double anchorOrder = groupMembers.Min(m => m.SortOrder);
            source.GroupId = existingGroupId;
            // Dragging always puts the incoming card above the previous cover.
            for (int i = 0; i < groupMembers.Count; i++)
                groupMembers[i].GroupOrder = i + 1;
            source.GroupOrder = 0;
            source.SortOrder = anchorOrder;

            Raise();
            return existingGroupId;
        }

        if (targetShotId is { } tid)
        {
            var target = _shots.FirstOrDefault(s => s.Id == tid);
            if (target is null) return null;

            // 如果目标已经在某个图集里，直接加入该图集
            if (target.GroupId is { } targetExistingGroup)
                return StackByDrag(sourceShotId, null, targetExistingGroup);

            if (oldGroupId is { } ogid)
                DetachMemberCore(ogid, sourceShotId);

            var newGroupId = Guid.NewGuid();
            double anchorOrder = target.SortOrder;
            target.GroupId = newGroupId;
            target.GroupOrder = 1;
            source.GroupId = newGroupId;
            source.GroupOrder = 0;
            source.SortOrder = anchorOrder;

            Raise();
            return newGroupId;
        }

        return null;
    }

    /// <summary>图集内部成员调序（保留原 GroupId、各成员 Pinned 状态与外部排序位置）。</summary>
    public bool ReorderGroupMember(Guid groupId, Guid shotId, int targetGroupOrder)
    {
        var members = GetGroup(groupId).ToList();
        if (members.Count < 2) return false;
        int fromIdx = members.FindIndex(m => m.Id == shotId);
        if (fromIdx < 0) return false;

        int clamped = Math.Clamp(targetGroupOrder, 0, members.Count - 1);
        if (clamped == fromIdx) return false;

        var item = members[fromIdx];
        members.RemoveAt(fromIdx);
        members.Insert(clamped, item);
        for (int i = 0; i < members.Count; i++)
            members[i].GroupOrder = i;

        Raise();
        return true;
    }

    /// <summary>
    /// 设为图集封面：将指定成员移至第一位（GroupOrder = 0），其他成员保持原有相对顺序。
    /// 若该成员已是封面则返回 false；不复制图片资产、不新增历史记录。
    /// </summary>
    public bool SetGroupCover(Guid groupId, Guid shotId)
    {
        var members = GetGroup(groupId).ToList();
        if (members.Count < 2) return false;
        int idx = members.FindIndex(m => m.Id == shotId);
        if (idx <= 0) return false; // 找不到或已经是第一位封面

        var cover = members[idx];
        members.RemoveAt(idx);
        members.Insert(0, cover);
        for (int i = 0; i < members.Count; i++)
            members[i].GroupOrder = i;

        Raise();
        return true;
    }

    /// <summary>
    /// 批量从图集中取出多个成员并保持原有相对顺序。
    /// 原图集仅剩 1 张时自动恢复为普通卡片，剩 0 张时自动清理空图集。
    /// </summary>
    public int DetachMembersFromGroup(Guid groupId, IReadOnlyCollection<Guid> shotIds)
    {
        if (shotIds.Count == 0) return 0;
        var idSet = new HashSet<Guid>(shotIds);
        var members = GetGroup(groupId);
        var toDetach = members.Where(m => idSet.Contains(m.Id)).ToList();
        if (toDetach.Count == 0) return 0;

        var anchorOrder = members[0].SortOrder;
        var step = 0.01;
        for (var i = 0; i < toDetach.Count; i++)
        {
            toDetach[i].GroupId = null;
            toDetach[i].GroupOrder = 0;
            toDetach[i].SortOrder = anchorOrder + (i + 1) * step;
        }

        var rest = members.Where(m => !idSet.Contains(m.Id)).ToList();
        if (rest.Count < 2)
        {
            foreach (var r in rest)
            {
                r.GroupId = null;
                r.GroupOrder = 0;
            }
        }
        else
        {
            for (var i = 0; i < rest.Count; i++)
                rest[i].GroupOrder = i;
        }

        InvalidateGroupIndex();
        Raise();
        return toDetach.Count;
    }

    /// <summary>
    /// 批量移除图集中的指定成员（仅影响所选项目，绝不误删整组；支持撤销）。
    /// 仅剩 1 张时自动恢复为普通卡片，剩 0 张时自动清理空图集。
    /// </summary>
    public int RemoveGroupMembers(Guid groupId, IReadOnlyCollection<Guid> shotIds)
    {
        if (shotIds.Count == 0) return 0;
        var idSet = new HashSet<Guid>(shotIds);
        var members = GetGroup(groupId);
        var targets = members.Where(m => idSet.Contains(m.Id)).ToList();
        if (targets.Count == 0) return 0;

        foreach (var t in targets)
        {
            if (_shots.Remove(t))
            {
                _bytes -= t.ApproxBytes;
                _undo.Push(t);
                while (_undo.Count > UndoDepth)
                {
                    var dropped = _undo.PopBottom();
                    if (dropped is not null) ReleaseUndo(dropped);
                }
            }
        }

        var rest = members.Where(m => !idSet.Contains(m.Id)).ToList();
        if (rest.Count < 2)
        {
            foreach (var r in rest)
            {
                r.GroupId = null;
                r.GroupOrder = 0;
            }
        }
        else
        {
            for (var i = 0; i < rest.Count; i++)
                rest[i].GroupOrder = i;
        }

        InvalidateGroupIndex();
        Raise();
        return targets.Count;
    }

    /// <summary>
    /// 统一多图/多图集混合合并（供 Alt 快速合并与 Ctrl 多选右键「合并为图集」共用）：
    /// - 支持：2+ 独立图、独立图+已有图集、多图集合并、多图集+多独立图混合；
    /// - 绝不创建嵌套图集，按稳定 Shot.Id 去重，保留原图集内部顺序；
    /// - 优先以首次选中的已有图集作为目标图集，新加入项排在目标图集上层；
    /// - 绝不改变图片原始数据、编辑状态或 Pinned 钉住状态；
    /// - 输出 <see cref="MergeUndoSnapshot"/> 支持一次完整撤销恢复原结构。
    /// </summary>
    public Guid? MergeSelectionIntoGroup(
        IReadOnlyList<LineSelectionItem> selection,
        out MergeUndoSnapshot? undoSnapshot)
    {
        undoSnapshot = null;
        if (selection is null || selection.Count == 0) return null;

        var resolved = ShotBatchOperations.ResolveUniqueShots(this, selection);
        if (resolved.Count < 2) return null;

        // 只有显式选中的整组能作为目标；单选成员不能携带未选中的同组图片。
        Guid? targetGroupId = selection.FirstOrDefault(x => x.GroupId is { } gid && IsGroupAlive(gid)).GroupId;
        if (resolved[0].GroupId is { } existingTarget && resolved.All(s => s.GroupId == existingTarget))
            return null;

        // 记录合并前所有受影响条目（包含目标图集全部现有成员及受牵连原图集残余成员）的完整快照
        var affectedGroupIds = new HashSet<Guid>();
        if (targetGroupId is { } tgid) affectedGroupIds.Add(tgid);
        foreach (var s in resolved)
        {
            if (s.GroupId is { } g) affectedGroupIds.Add(g);
        }

        var snapshotMap = new Dictionary<Guid, ShotStructureSnapshot>();
        void RecordSnapshot(Shot s)
        {
            if (!snapshotMap.ContainsKey(s.Id))
                snapshotMap[s.Id] = new ShotStructureSnapshot(s.Id, s.GroupId, s.GroupOrder, s.SortOrder);
        }
        foreach (var s in resolved) RecordSnapshot(s);
        foreach (var gid in affectedGroupIds)
        {
            foreach (var m in GetGroup(gid)) RecordSnapshot(m);
        }

        Guid finalGroupId;
        double anchorSortOrder;
        var finalOrder = new List<Shot>(resolved.Count + 8);
        var placedIds = new HashSet<Guid>();

        if (targetGroupId is { } keepGid)
        {
            finalGroupId = keepGid;
            var targetMembers = GetGroup(keepGid);
            anchorSortOrder = targetMembers.Min(m => m.SortOrder);

            // 新加入的图片/其他图集成员排在目标图集上层（保留各自原有顺序）
            foreach (var s in resolved)
            {
                if (s.GroupId == keepGid) continue;
                if (placedIds.Add(s.Id)) finalOrder.Add(s);
            }
            // 目标图集原有成员紧随其后，完整保留其原有内部顺序
            foreach (var m in targetMembers)
            {
                if (placedIds.Add(m.Id)) finalOrder.Add(m);
            }
        }
        else
        {
            finalGroupId = Guid.NewGuid();
            anchorSortOrder = resolved[0].SortOrder;
            foreach (var s in resolved)
            {
                if (placedIds.Add(s.Id)) finalOrder.Add(s);
            }
        }

        // 先写入新图集归属与顺序（不碰 Pinned / Asset / Text / ImageRevision）
        for (var i = 0; i < finalOrder.Count; i++)
        {
            finalOrder[i].GroupId = finalGroupId;
            finalOrder[i].GroupOrder = i;
            finalOrder[i].SortOrder = anchorSortOrder;
        }

        // 清理其他原图集被抽走成员后的残余：剩 1 张自动解散，剩 ≥2 张重排 GroupOrder
        foreach (var oldGid in affectedGroupIds)
        {
            if (oldGid == finalGroupId) continue;
            var rest = _shots.Where(s => s.GroupId == oldGid).OrderBy(s => s.GroupOrder).ToList();
            if (rest.Count == 1)
            {
                rest[0].GroupId = null;
                rest[0].GroupOrder = 0;
            }
            else if (rest.Count >= 2)
            {
                for (var i = 0; i < rest.Count; i++) rest[i].GroupOrder = i;
            }
        }

        undoSnapshot = new MergeUndoSnapshot(finalGroupId, snapshotMap.Values.ToList());
        InvalidateGroupIndex();
        Raise();
        return finalGroupId;
    }

    /// <summary>撤销上一次图集合并，完整恢复原图集、独立卡片、成员顺序及原始位置。</summary>
    public bool UndoMerge(MergeUndoSnapshot? snapshot)
    {
        if (snapshot is null || snapshot.PreviousStates.Count == 0) return false;
        var byId = _shots.ToDictionary(s => s.Id);
        var restoredAny = false;

        foreach (var st in snapshot.PreviousStates)
        {
            if (!byId.TryGetValue(st.ShotId, out var shot)) continue;
            shot.GroupId = st.GroupId;
            shot.GroupOrder = st.GroupOrder;
            shot.SortOrder = st.SortOrder;
            restoredAny = true;
        }

        if (!restoredAny) return false;
        InvalidateGroupIndex();
        Raise();
        return true;
    }

    /// <summary>批量移除任意多选集合（去重后的全部 Shot，支持撤销，不误删未选成员）。</summary>
    public int RemoveSelectionBatch(IReadOnlyList<LineSelectionItem> selection)
    {
        var shots = ShotBatchOperations.ResolveUniqueShots(this, selection);
        if (shots.Count == 0) return 0;

        var affectedGroups = new HashSet<Guid>();
        foreach (var shot in shots)
        {
            if (shot.GroupId is { } gid) affectedGroups.Add(gid);
            _bytes -= shot.ApproxBytes;
            _shots.Remove(shot);
        }
        var removed = shots.Count;
        var survivors = _shots.Where(x => x.GroupId is { } g && affectedGroups.Contains(g))
            .Select(x => new ShotStructureSnapshot(x.Id, x.GroupId, x.GroupOrder, x.SortOrder)).ToArray();
        _batchUndo.Add(shots[0].Id, (shots.ToArray(), survivors));
        _undo.Push(shots[0]);
        while (_undo.Count > UndoDepth)
            if (_undo.PopBottom() is { } dropped) ReleaseUndo(dropped);

        foreach (var gid in affectedGroups)
        {
            var rest = _shots.Where(s => s.GroupId == gid).OrderBy(s => s.GroupOrder).ToList();
            if (rest.Count == 1)
            {
                rest[0].GroupId = null;
                rest[0].GroupOrder = 0;
            }
            else if (rest.Count >= 2)
            {
                for (var i = 0; i < rest.Count; i++) rest[i].GroupOrder = i;
            }
        }

        if (removed > 0)
        {
            InvalidateGroupIndex();
            Raise();
        }
        return removed;
    }

    /// <summary>把图集成员取出到绳子指定槽位（原图集仅剩 1 张时自动平滑解除分组）。</summary>
    public bool DetachMemberToSlot(Guid groupId, Guid shotId, int? targetVisualIndex = null)
    {
        var members = GetGroup(groupId);
        if (members.Count == 0 || members.All(m => m.Id != shotId)) return false;

        DetachMemberCore(groupId, shotId);
        InvalidateGroupIndex();

        if (targetVisualIndex is { } idx)
        {
            if (ReorderSlot(shotId, null, idx))
                return true;
        }

        Raise();
        return true;
    }

    private bool DetachMemberCore(Guid groupId, Guid shotId)
    {
        var members = GetGroup(groupId);
        var target = members.FirstOrDefault(s => s.Id == shotId);
        if (target is null) return IsGroupAlive(groupId);

        target.GroupId = null;
        target.GroupOrder = 0;

        var rest = members.Where(s => s.Id != shotId).ToList();
        if (rest.Count < 2)
        {
            foreach (var shot in rest)
            {
                shot.GroupId = null;
                shot.GroupOrder = 0;
            }
            return false;
        }

        for (var i = 0; i < rest.Count; i++) rest[i].GroupOrder = i;
        return true;
    }

    /// <summary>撤销后如果栈顶连续弹回的是同组成员，自动重建组关系（撤销粒度=组的另一半）。</summary>
    private void InvalidateGroupIndex()
    {
        _groupIndex = null;
        _idIndex = null;
    }

    private static void LogStack(string message) => System.Diagnostics.Debug.WriteLine($"[stack] {message}");

    private void Raise()
    {
        InvalidateGroupIndex();
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

internal static class StackExtensions
{
    // Stack<T> 没有 RemoveBottom；用临时栈反转并返回被挤出的最底元素。
    public static T? PopBottom<T>(this Stack<T> stack)
    {
        if (stack.Count == 0) return default;
        var keep = stack.ToArray(); // 栈顶在前
        var bottom = keep[^1];
        stack.Clear();
        for (var i = keep.Length - 2; i >= 0; i--) stack.Push(keep[i]);
        return bottom;
    }
}
