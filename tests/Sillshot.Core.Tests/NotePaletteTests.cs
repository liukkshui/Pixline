using Sillshot.Core;
using Xunit;

public sealed class NotePaletteTests
{
    private sealed class FakeClock : IClock
    {
        public DateTime Now { get; set; } = new DateTime(2026, 12, 29, 22, 0, 0);
    }

    [Fact]
    public void PaletteContainsSixOfficialHexColors()
    {
        Assert.Equal(6, NotePalette.All.Count);
        Assert.Contains(NotePalette.All, c => c.BaseHex == "#FFF4CC");
        Assert.Contains(NotePalette.All, c => c.BaseHex == "#DFEEFF");
        Assert.Contains(NotePalette.All, c => c.BaseHex == "#DEF4E7");
        Assert.Contains(NotePalette.All, c => c.BaseHex == "#EBE4FC");
        Assert.Contains(NotePalette.All, c => c.BaseHex == "#FFE4E8");
        Assert.Contains(NotePalette.All, c => c.BaseHex == "#F5F5F7");
    }

    [Fact]
    public void AutoColorAvoidsAdjacentDuplicateAndSpreadsEvenly()
    {
        var picked = new List<string?>();
        for (var i = 0; i < 12; i++)
        {
            var next = NotePalette.PickAutoColor(picked);
            if (picked.Count > 0) Assert.NotEqual(picked[^1], next);
            picked.Add(next);
        }

        // 前 6 张应恰好覆盖全部 6 种颜色
        Assert.Equal(6, picked.Take(6).Distinct().Count());
    }

    [Fact]
    public void ShotStorePreservesNoteColorAcrossEditAndManualOverride()
    {
        var store = new ShotStore(maxShots: 20, clock: new FakeClock());
        var n1 = store.AddText("第一条");
        var n2 = store.AddText("第二条");

        Assert.NotNull(n1.NoteColorKey);
        Assert.NotNull(n2.NoteColorKey);
        Assert.NotEqual(n1.NoteColorKey, n2.NoteColorKey);

        Assert.True(store.SetNoteColor(n1.Id, NotePalette.Sakura));
        Assert.Equal(NotePalette.Sakura, n1.NoteColorKey);
        Assert.True(n1.NoteColorManual);

        // 编辑文字后必须保留原颜色和手动标志
        Assert.True(store.ReplaceText(n1.Id, "第一条（已修改）"));
        Assert.Equal("第一条（已修改）", n1.Text);
        Assert.Equal(NotePalette.Sakura, n1.NoteColorKey);
        Assert.True(n1.NoteColorManual);
    }

    [Fact]
    public void ManualNoteColorOverridesAutoMode()
    {
        var store = new ShotStore(maxShots: 20, clock: new FakeClock());
        var note = store.AddText("固定色", NotePalette.Lavender, manualColor: true);
        Assert.Equal(NotePalette.Lavender, note.NoteColorKey);
        Assert.True(note.NoteColorManual);
    }
}
