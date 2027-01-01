namespace Sillshot.Core;

/// <summary>晾衣绳多选条目（统一表达独立卡片、收起图集或展开图集成员，全部基于稳定 ID）。</summary>
public readonly record struct LineSelectionItem(Guid? ShotId, Guid? GroupId)
{
    public static LineSelectionItem ForShot(Guid shotId) => new(shotId, null);
    public static LineSelectionItem ForGroup(Guid groupId) => new(null, groupId);
    public bool IsGroup => GroupId.HasValue;
    public bool IsShot => ShotId.HasValue && !GroupId.HasValue;
}

/// <summary>单张卡片在合并前的原始位置与分组快照，用于合并后一次完整撤销。</summary>
public readonly record struct ShotStructureSnapshot(
    Guid ShotId,
    Guid? GroupId,
    int GroupOrder,
    double SortOrder);

/// <summary>图集合并操作的撤销快照：可完整还原原图集、独立卡片、成员顺序及原始排序位置。</summary>
public sealed class MergeUndoSnapshot
{
    public Guid CreatedOrTargetGroupId { get; }
    public IReadOnlyList<ShotStructureSnapshot> PreviousStates { get; }

    public MergeUndoSnapshot(Guid targetGroupId, IReadOnlyList<ShotStructureSnapshot> previousStates)
    {
        CreatedOrTargetGroupId = targetGroupId;
        PreviousStates = previousStates;
    }
}

/// <summary>
/// 第 10.5 项统一多选解析与去重工具（纯逻辑，零 WPF 依赖）。
/// </summary>
public static class ShotBatchOperations
{
    /// <summary>
    /// 按选择顺序展开所有图集与独立条目，严格按稳定 Shot.Id 去重，并保持原图集内部排列顺序。
    /// 若同时选中了某图集及其内部某张成员，不会重复计数或重复导出。
    /// </summary>
    public static IReadOnlyList<Shot> ResolveUniqueShots(
        ShotStore store,
        IReadOnlyList<LineSelectionItem> selection)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (selection is null || selection.Count == 0) return Array.Empty<Shot>();

        var seen = new HashSet<Guid>();
        var result = new List<Shot>(selection.Count * 2);

        for (var i = 0; i < selection.Count; i++)
        {
            var item = selection[i];
            if (item.GroupId is { } gid)
            {
                var members = store.GetGroup(gid);
                for (var m = 0; m < members.Count; m++)
                {
                    if (seen.Add(members[m].Id))
                        result.Add(members[m]);
                }
            }
            else if (item.ShotId is { } sid)
            {
                var shot = store.FindById(sid);
                if (shot is not null && seen.Add(shot.Id))
                    result.Add(shot);
            }
        }

        return result;
    }

    /// <summary>统计去重后的实际项目总数（图片与便笺）。</summary>
    public static int CountUniqueShots(ShotStore store, IReadOnlyList<LineSelectionItem> selection) =>
        ResolveUniqueShots(store, selection).Count;
}
