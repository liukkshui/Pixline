namespace Sillshot.Core.Tests;

using System.Windows.Media;
using System.Windows.Media.Imaging;
using Xunit;

/// <summary>
/// 历史记录容器（v1.0）。用户的核心要求：
/// 「历史记录中不保存编辑后的照片，只存原图」+「什么都不保存（不落盘）」。
/// 这两条都必须有可执行的判据。
/// </summary>
public class HistoryStoreTests
{
    private static BitmapSource MakeImage(int w = 4, int h = 4)
    {
        var pixels = new byte[w * h * 4];
        return BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
    }

    [Fact]
    public void AddImageAndTextBothLandInTheSameTimeline()
    {
        var store = new HistoryStore();
        store.AddImage(MakeImage());
        store.AddText("一段复制的文字");

        Assert.Equal(2, store.Count);
        Assert.Equal(HistoryKind.Image, store.Entries[0].Kind);
        Assert.Equal(HistoryKind.Text, store.Entries[1].Kind);
    }

    [Fact]
    public void BlankTextIsIgnored()
    {
        var store = new HistoryStore();

        Assert.Null(store.AddText(""));
        Assert.Null(store.AddText("   "));
        Assert.Null(store.AddText("\n\t"));
        Assert.Null(store.AddText(null));

        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void FilterImagesOnlyExcludesText()
    {
        var store = new HistoryStore();
        store.AddImage(MakeImage());
        store.AddText("文字 A");
        store.AddImage(MakeImage(6, 6));

        var images = store.Query(HistoryFilter.ImagesOnly);

        Assert.Equal(2, images.Count);
        Assert.All(images, e => Assert.Equal(HistoryKind.Image, e.Kind));
    }

    [Fact]
    public void FilterTextOnlyExcludesImages()
    {
        var store = new HistoryStore();
        store.AddImage(MakeImage());
        store.AddText("文字 A");
        store.AddText("文字 B");

        var texts = store.Query(HistoryFilter.TextOnly);

        Assert.Equal(2, texts.Count);
        Assert.All(texts, e => Assert.Equal(HistoryKind.Text, e.Kind));
    }

    [Fact]
    public void FilterAllReturnsEverything()
    {
        var store = new HistoryStore();
        store.AddImage(MakeImage());
        store.AddText("文字");

        Assert.Equal(2, store.Query(HistoryFilter.All).Count);
    }

    [Fact]
    public void QueryReturnsNewestFirst()
    {
        // 界面按时间倒序显示：最新的一条在最上面
        var store = new HistoryStore();
        store.AddText("最早");
        store.AddText("中间");
        store.AddText("最新");

        var items = store.Query(HistoryFilter.All);

        Assert.Equal("最新", items[0].Text);
        Assert.Equal("最早", items[2].Text);
    }

    [Fact]
    public void CapacityDropsOldestNotNewest()
    {
        // 历史记录追求「按时间回看」，满了要丢最旧的
        var store = new HistoryStore(capacity: 3);
        store.AddText("1");
        store.AddText("2");
        store.AddText("3");
        store.AddText("4");

        Assert.Equal(3, store.Count);
        Assert.DoesNotContain(store.Entries, e => e.Text == "1");
        Assert.Equal("4", store.Entries[^1].Text);
    }

    [Fact]
    public void ClearEmptiesEverything()
    {
        var store = new HistoryStore();
        store.AddImage(MakeImage());
        store.AddText("文字");

        store.Clear();

        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void ChangedFiresOnAddRemoveAndClear()
    {
        var store = new HistoryStore();
        var fired = 0;
        store.Changed += (_, _) => fired++;

        store.AddText("a");
        Assert.Equal(1, fired);

        store.AddImage(MakeImage());
        Assert.Equal(2, fired);

        store.Remove(store.Entries[0].Id);
        Assert.Equal(3, fired);

        store.Clear();
        Assert.Equal(4, fired);
    }

    [Fact]
    public void ClearOnEmptyDoesNotFireChanged()
    {
        // 启动时无条件调 Clear 清理，没内容时不该产生一次无意义的通知
        var store = new HistoryStore();
        var fired = 0;
        store.Changed += (_, _) => fired++;

        store.Clear();

        Assert.Equal(0, fired);
    }

    [Fact]
    public void ImageEntryReportsPixelBytes()
    {
        var store = new HistoryStore();
        var e = store.AddImage(MakeImage(10, 10));

        // Bgra32 = 4 字节/像素
        Assert.Equal(10 * 10 * 4, e.ApproxBytes);
    }

    [Fact]
    public void TextEntryReportsCharacterBytes()
    {
        var store = new HistoryStore();
        var e = store.AddText("四个字符");

        Assert.Equal(4 * 2, e.ApproxBytes);
    }
}

/// <summary>
/// 已编辑照片容器（v1.0）。与历史记录分开存放，这条分层是用户明确要求的。
/// </summary>
public class EditedStoreTests
{
    private static BitmapSource MakeImage(int w = 4, int h = 4)
    {
        var pixels = new byte[w * h * 4];
        return BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
    }

    [Fact]
    public void AddRecordsEditResult()
    {
        var store = new EditedStore();
        store.Add(MakeImage());

        Assert.Equal(1, store.Count);
    }

    [Fact]
    public void SourceHistoryIdIsOptional()
    {
        var store = new EditedStore();
        var src = Guid.NewGuid();
        store.Add(MakeImage(), src);
        store.Add(MakeImage());

        Assert.Equal(src, store.Entries[0].SourceHistoryId);
        Assert.Null(store.Entries[1].SourceHistoryId);
    }

    [Fact]
    public void QueryIsNewestFirst()
    {
        var store = new EditedStore();
        store.Add(MakeImage(2, 2));
        store.Add(MakeImage(8, 8));

        var items = store.QueryNewestFirst();

        Assert.Equal(8, items[0].Image.PixelWidth);
        Assert.Equal(2, items[1].Image.PixelWidth);
    }

    [Fact]
    public void CapacityDropsOldest()
    {
        var store = new EditedStore(capacity: 2);
        store.Add(MakeImage(2, 2));
        store.Add(MakeImage(4, 4));
        store.Add(MakeImage(6, 6));

        Assert.Equal(2, store.Count);
        Assert.Equal(4, store.Entries[0].Image.PixelWidth);
    }

    [Fact]
    public void ClearEmptiesEverything()
    {
        var store = new EditedStore();
        store.Add(MakeImage());

        store.Clear();

        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void HistoryAndEditedAreSeparate()
    {
        // 用户要求：原图进历史记录，成品进已编辑照片，两份清单互不替代
        var history = new HistoryStore();
        var edited = new EditedStore();

        var original = history.AddImage(MakeImage(10, 10));
        edited.Add(MakeImage(20, 20), original.Id);

        Assert.Equal(1, history.Count);
        Assert.Equal(1, edited.Count);
        Assert.Equal(10, history.Entries[0].Image!.PixelWidth);
        Assert.Equal(20, edited.Entries[0].Image.PixelWidth);
    }
}

/// <summary>
/// v1.0 新增设置项与关闭行为解析。
/// </summary>
public class AppSettingsV1Tests
{
    [Fact]
    public void NewSwitchesDefaultToOn()
    {
        // 默认值必须保持升级前的既有行为，不能悄悄改变用户习惯
        var s = new AppSettings();

        Assert.True(s.TextToLine);
        Assert.True(s.OverwriteOnEdit);
        Assert.True(s.CopyAfterCapture);
    }

    [Fact]
    public void CloseActionDefaultsToAsk()
    {
        var s = new AppSettings();

        Assert.Equal(CloseActionValue.Ask, s.CloseAction);
    }

    [Fact]
    public void LineCapacityDefaultsToThirty()
    {
        // v1.0 用户要求：绳子最大张数上限 30
        var s = new AppSettings();

        Assert.Equal(30, s.LineCapacity);
        Assert.Equal(30, CloseActionValue.MaxLineCapacity);
    }

    [Theory]
    [InlineData("exit", "exit")]
    [InlineData("EXIT", "exit")]
    [InlineData("tray", "tray")]
    [InlineData("  Tray  ", "tray")]
    [InlineData("ask", "ask")]
    [InlineData("乱写的东西", "ask")]
    [InlineData("", "ask")]
    [InlineData(null, "ask")]
    public void CloseActionNormalizeFallsBackToAsk(string? input, string expected)
    {
        // 无法识别一律回到 ask：最安全，不会让用户意外丢失程序
        Assert.Equal(expected, CloseActionValue.Normalize(input));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(30, 30)]
    [InlineData(31, 30)]
    [InlineData(500, 30)]
    [InlineData(-10, 1)]
    public void CapacityIsClampedToOneThroughThirty(int input, int expected)
    {
        Assert.Equal(expected, CloseActionValue.ClampCapacity(input));
    }

    [Fact]
    public void CloseActionDescribeCoversAllThreeStates()
    {
        Assert.Contains("退出", CloseActionValue.Describe(CloseActionValue.Exit));
        Assert.Contains("托盘", CloseActionValue.Describe(CloseActionValue.MinimizeToTray));
        Assert.Contains("询问", CloseActionValue.Describe(CloseActionValue.Ask));
    }
}
