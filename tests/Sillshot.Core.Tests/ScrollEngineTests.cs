using Sillshot.Core.ScrollCapture;
using Xunit;

public class ScrollEngineTests
{
    const int W = 320, H = 240;
    static byte[] Frame(int start, int height = H, bool chrome = false, bool sparse = false, bool repeat = false)
    {
        var data = new byte[W*height*4];
        for (int y = 0; y < height; y++)
        {
            int row = start+y;
            var rng = new Random(1000+(repeat ? row%30 : row));
            for (int x = 0; x < W; x++)
            {
                int i = (y*W+x)*4;
                int value = sparse ? (row%23 < 8 && x < 90 && rng.Next(4)==0 ? 0 : 255) : rng.Next(256);
                if (chrome && y < 24) value = (x+y)%128;
                if (chrome && height-y <= 24) value += (255-value)*(25-height+y)/24;
                data[i] = data[i+1] = data[i+2] = (byte)value;
                data[i+3] = 255;
            }
        }
        return data;
    }

    static void Check(ScrollEngine e, byte[] expected)
    {
        Assert.Equal(expected.Length, e.Height*W*4);
        var actual = new byte[expected.Length];
        e.Snapshot().CopyPixels(actual,W*4,0);
        Assert.True(expected.AsSpan().SequenceEqual(actual));
    }

    [Fact] public void RevisitingExistingAreaDoesNotDuplicateRows()
    {
        var e = new ScrollEngine(W,H);
        foreach (int y in new[]{0,60,125,80,150})
        {
            e.Append(Frame(y));
            Assert.True(e.Snapshot(true).IsFrozen);
            Assert.True(e.Snapshot().IsFrozen);
        }
        Check(e,Frame(0,H+150));
        Assert.True(e.Undo());
        Check(e,Frame(0,H+125));
    }

    [Fact] public void PrependAndUndoRestoreBothEdges()
    {
        var e = new ScrollEngine(W,H);
        e.Append(Frame(70,H,true));
        Assert.Equal(-70,e.Append(Frame(0,H,true)).Dy);
        Check(e,Frame(0,H+70,true));
        Assert.True(e.Undo());
        Check(e,Frame(70,H,true));
        Assert.False(e.Undo());
    }

    [Fact] public void ReplacesFadedFooterAndKeepsOnlyOneHeader()
    {
        var e = new ScrollEngine(W,H);
        foreach (int y in new[]{0,60,135}) e.Append(Frame(y,H,true));
        Check(e,Frame(0,H+135,true));
    }

    [Fact] public void SparseTextPreservesWhitespace()
    {
        var e = new ScrollEngine(W,H);
        e.Append(Frame(0,sparse:true));
        Assert.Equal(77,e.Append(Frame(77,sparse:true)).Dy);
        Check(e,Frame(0,H+77,sparse:true));
    }

    [Fact] public void RejectsAmbiguousPeriodicRows()
    {
        var e = new ScrollEngine(W,H);
        e.Append(Frame(0,repeat:true));
        Assert.Equal(StitchStatus.NoOverlap,e.Append(Frame(65,repeat:true)).Status);
        Check(e,Frame(0,repeat:true));
    }

    [Fact] public void FailedCandidatesDoNotChangeReferenceOrCanvas()
    {
        var e = new ScrollEngine(W,H,H+50);
        e.Append(Frame(0));
        Assert.Equal(StitchStatus.NoOverlap,e.Append(Frame(500)).Status);
        Assert.Equal(StitchStatus.HeightLimit,e.Append(Frame(60)).Status);
        Assert.False(e.CanUndo);
        Check(e,Frame(0));
        Assert.Equal(50,e.Append(Frame(50)).Dy);
        Check(e,Frame(0,H+50));
    }

    [Fact] public void IgnoresBlinkingCaretWithoutLosingReference()
    {
        var e = new ScrollEngine(W,H);
        e.Append(Frame(0));
        var blink = Frame(0);
        for (int y = 40; y < 60; y++) blink[(y*W+40)*4] ^= 255;
        Assert.Equal(StitchStatus.Ok,e.Append(blink).Status);
        Assert.False(e.CanUndo);
        Assert.Equal(70,e.Append(Frame(70)).Dy);
        Check(e,Frame(0,H+70));
    }

    [Fact] public void FindsEdgesWithConstantGreenChannel()
    {
        static byte[] Red(int start)
        {
            var data = Frame(start);
            for (int i=0; i<data.Length; i+=4) data[i] = data[i+1] = 0;
            return data;
        }
        var e = new ScrollEngine(W,H);
        e.Append(Red(0));
        Assert.Equal(66,e.Append(Red(66)).Dy);
    }

    [Fact] public void SparseStrokesBeyondFadeDoNotInvalidateCleanOverlap()
    {
        var first = Frame(0);
        // Simulate a floating footer followed by a few still-visible text strokes.
        Array.Fill(first, (byte)255, (H-24)*W*4, 18*W*4);
        var e = new ScrollEngine(W,H);
        e.Append(first);
        Assert.Equal(60,e.Append(Frame(60)).Dy);
        Check(e,Frame(0,H+60));
    }

    [Fact] public void BrokenTextInMiddleIsNotDiscardedAsChrome()
    {
        var e = new ScrollEngine(W,H);
        e.Append(Frame(0));
        var next = Frame(60);
        Array.Fill(next,(byte)255,80*W*4,18*W*4);
        Assert.Equal(StitchStatus.NoOverlap,e.Append(next).Status);
        Check(e,Frame(0));
    }

    [Fact] public void FixedSidebarDoesNotDefeatMovingPane()
    {
        byte[] Pane(int start)
        {
            var data = Frame(start);
            var side = Frame(800);
            for (int y = 0; y < H; y++)
                Array.Copy(side,y*W*4,data,y*W*4,123*4);
            return data;
        }
        var e = new ScrollEngine(W,H);
        e.Append(Pane(120));
        Assert.Equal(-75,e.Append(Pane(45),-1).Dy);
        Assert.Equal(-45,e.Append(Pane(0),-1).Dy);
        Assert.Equal(H+120,e.Height);
    }

    [Fact] public void OppositeAutoMotionCannotMutateCanvas()
    {
        var e = new ScrollEngine(W,H);
        e.Append(Frame(0));
        Assert.Equal(StitchStatus.NoOverlap,e.Append(Frame(65),-1).Status);
        Check(e,Frame(0));
        Assert.Equal(65,e.Append(Frame(65),1).Dy);
    }

    [Fact] public void HoverAfterPrependDoesNotReportFailure()
    {
        var e = new ScrollEngine(W,H);
        e.Append(Frame(100));
        Assert.Equal(-60,e.Append(Frame(40)).Dy);
        var hover = Frame(40);
        for(int y=66; y<86; y++) Array.Fill(hover,(byte)0,(W*y+75)*4,45*4);
        var r = e.Append(hover);
        Assert.Equal(StitchStatus.Ok,r.Status);
        Assert.Equal(0,r.Dy);
        Assert.Equal(-40,e.Append(Frame(0)).Dy);
        Check(e,Frame(0,H+100));
    }

    // Stable file/process names on the left; independently refreshing metrics
    // on the right. The selection can move without the viewport moving.
    private static byte[] ListFrame(int start, int tick, int selected = -1)
    {
        var data = Frame(start,sparse:true);
        for (int y=0; y<H; y++)
        {
            var random = new Random(91*tick + (start+y)*1031);
            for (int x=0; x<W; x++)
            {
                int i = (y*W+x)*4;
                if (x >= W/2)
                {
                    bool digit = (start+y)%23 < 9 && x%40 < 24 && random.Next(4)==0;
                    data[i] = data[i+1] = data[i+2] = (byte)(digit ? 25 : 248 - random.Next(4)*12);
                }
                if ((start+y)/23 == selected)
                {
                    if (x == 1) { data[i+2] = 150; continue; }
                    data[i+1] = (byte)(data[i+1]*.88);
                    data[i+2] = (byte)(data[i+2]*.77);
                }
            }
        }
        return data;
    }

    [Fact] public void SelectingAndChangingFilesDoesNotBreakNextScroll()
    {
        var e = new ScrollEngine(W,H);
        var first = ListFrame(0,0);
        e.Append(first);
        foreach (int row in new[]{2,7,4})
        {
            var r = e.Append(ListFrame(0,0,row));
            Assert.Equal(StitchStatus.Ok,r.Status);
            Assert.Equal(0,r.Dy);
        }
        Check(e,first);
        Assert.False(e.CanUndo);
        Assert.Equal(69,e.Append(ListFrame(69,0,4)).Dy);
    }

    [Fact] public void LiveMetricsNeverAddRowsOnRefresh()
    {
        var e = new ScrollEngine(W,H);
        e.Append(ListFrame(0,0));
        for (int tick=1; tick<=5; tick++)
        {
            var r = e.Append(ListFrame(0,tick));
            Assert.Equal(StitchStatus.Ok,r.Status);
            Assert.Equal(0,r.Dy);
        }
        Assert.Equal(H,e.Height);
        Assert.False(e.CanUndo);
    }

    [Fact] public void LiveMetricsScrollBothWaysAndUndo()
    {
        var e = new ScrollEngine(W,H);
        var first = ListFrame(93,0);
        e.Append(first);
        Assert.Equal(69,e.Append(ListFrame(162,1),1).Dy);
        Assert.Equal(-92,e.Append(ListFrame(70,2),-1).Dy);
        Assert.Equal(H+92,e.Height);
        Assert.True(e.Undo());
        Assert.True(e.Undo());
        Check(e,first);
    }

    [Fact] public void StructuralSettlingDistinguishesRefreshFromMovement()
    {
        var e = new ScrollEngine(W,H);
        Assert.True(e.HasStableAnchors(ListFrame(0,1),ListFrame(0,2)));
        Assert.False(e.HasStableAnchors(ListFrame(0,1),ListFrame(69,2)));
        Assert.False(e.HasStableAnchors(Frame(0),Frame(700)));
    }

    private static byte[] AnimatedGrid(int scroll, int tick)
    {
        var data = Frame(10000*tick);
        for (int y = 0; y < H; y++)
            if ((y+scroll)%83 < 6) Array.Fill(data,(byte)225,y*W*4,W*4);
        return data;
    }

    [Fact] public void AnimatedGuttersValidateNativeEstimateInBothDirections()
    {
        var e = new ScrollEngine(W,H);
        e.Append(AnimatedGrid(0,1));
        Assert.Equal(StitchStatus.Ok,e.Append(AnimatedGrid(0,2),0,0).Status);
        Assert.Equal(57,e.Append(AnimatedGrid(57,3),1,59).Dy);
        Assert.Equal(-57,e.Append(AnimatedGrid(0,4),-1,-56).Dy);
        Assert.Equal(H+57,e.Height);
        Assert.True(e.Undo());
        Check(e,AnimatedGrid(0,1));
    }

    [Fact] public void NativeHintAloneCannotJoinUnrelatedFrames()
    {
        var e = new ScrollEngine(W,H);
        e.Append(AnimatedGrid(0,1));
        Assert.Equal(StitchStatus.NoOverlap,e.Append(AnimatedGrid(57,2),1,25).Status);
        Assert.Equal(StitchStatus.NoOverlap,e.Append(Frame(9000),1,57).Status);
        Assert.Equal(StitchStatus.NoOverlap,e.Append(AnimatedGrid(57,2),1,210).Status);
        Assert.Equal(H,e.Height);
    }

    [Fact] public void NativePositionUsesPaneNotSelectionAndRejectsLayoutChanges()
    {
        var start = new ScrollPosition("pane",800,20,25);
        var end = start with { Percent = 30 };
        Assert.Equal(160,start.Estimate(end) ?? -1);
        Assert.Equal(-160,end.Estimate(start) ?? 0);
        Assert.True(start.Estimate(end with { Pane = "other" }) == null);
        Assert.True(start.Estimate(end with { ViewSize = 19 }) == null);
        Assert.True(start.Estimate(end with { Percent = double.NaN }) == null);
    }

    [Fact] public void UnevenCardLayoutWorksWithoutNativeProvider()
    {
        byte[] Grid(int scroll,int tick)
        {
            var frame = Frame(10000*tick);
            foreach (var (start,size) in new[] { (75,5),(149,8),(210,4) })
                Array.Fill(frame,(byte)237,(start-scroll)*W*4,size*W*4);
            return frame;
        }
        var e = new ScrollEngine(W,H);
        e.Append(Grid(0,1));
        Assert.True(e.HasStableAnchors(Grid(0,1),Grid(0,2)));
        Assert.Equal(44,e.Append(Grid(44,3)).Dy);
        Assert.Equal(-44,e.Append(Grid(0,4)).Dy);
        Assert.Equal(H+44,e.Height);
    }

    [Fact] public void MotionAcrossAnimatedTilesUsesTexturedSeparator()
    {
        byte[] Tiles(int offset,int tick)
        {
            var a = Frame(10000*tick);
            var b = Frame(offset);
            for (int y = 0; y < H; y++)
            {
                int row = y+offset;
                if (row%42 < 12) Array.Copy(b,y*W*4,a,y*W*4,W*4);
            }
            return a;
        }
        var e = new ScrollEngine(W,H);
        e.Append(Tiles(0,1));
        Assert.Equal(53,e.Append(Tiles(53,2)).Dy);
        Assert.Equal(-53,e.Append(Tiles(0,3)).Dy);
        Assert.Equal(H+53,e.Height);
    }

    [Fact] public void RepeatedAnimatedRowsDoNotInventScroll()
    {
        var e = new ScrollEngine(W,H);
        e.Append(AnimatedGrid(0,1));
        Assert.Equal(StitchStatus.Ok,e.Append(AnimatedGrid(0,3)).Status);
        Assert.Equal(StitchStatus.NoOverlap,e.Append(AnimatedGrid(57,2)).Status);
        Assert.Equal(H,e.Height);
    }

    [Fact] public void ManualConfirmationSupportsPrependAndExactUndo()
    {
        var e = new ScrollEngine(W,H);
        e.Append(Frame(70));
        Assert.Equal(-70,e.AppendConfirmed(Frame(0),-70).Dy);
        Check(e,Frame(0,H+70));
        Assert.True(e.Undo());
        Check(e,Frame(70));
        Assert.Equal(41,e.AppendConfirmed(Frame(111),41).Dy);
        Check(e,Frame(70,H+41));
    }

    [Fact] public void SegmentedCanvasSurvivesAlternatingGrowthAndUndo()
    {
        var e = new ScrollEngine(W,H);
        e.AppendOwned(Frame(300));
        foreach (int y in new[] { 210,120,30,120,210,300,390,480 })
        {
            Assert.Equal(StitchStatus.Ok,e.AppendOwned(Frame(y)).Status);
            e.Snapshot(true);
        }
        Check(e,Frame(30,H+450));
        for (int i = 0; i < 5; i++) Assert.True(e.Undo());
        Check(e,Frame(300,H));
        Assert.Equal(99,e.AppendOwned(Frame(399)).Dy);
        Check(e,Frame(300,H+99));
    }

    [Fact] public void BorrowedFramesAndFrozenSnapshotsRemainIndependent()
    {
        var e = new ScrollEngine(W,H);
        var source = Frame(0);
        e.Append(source);
        var original = e.Snapshot();
        Array.Clear(source);
        Assert.Equal(99,e.Append(Frame(99)).Dy);
        var pixels = new byte[source.Length];
        original.CopyPixels(pixels,W*4,0);
        Assert.True(original.IsFrozen);
        Assert.True(pixels.AsSpan().SequenceEqual(Frame(0)));
    }

    [Fact] public void StillComparisonIncludesBlockEdgesAndTail()
    {
        var a = new byte[8192*3+4];
        var b = a.ToArray();
        b[8192-1] = 255;
        b[8192] = b[8192*2-4] = b[8192*2] = 1;
        Assert.True(ScrollEngine.IsStill(a,b));
        b[^2] = 1;
        Assert.False(ScrollEngine.IsStill(a,b));
    }

    [Fact] public void UndoAfterAnimatedRevisitRestoresCanvasNotReference()
    {
        var e = new ScrollEngine(W,H);
        e.AppendOwned(Frame(0));
        e.AppendConfirmed(Frame(80),80);
        e.AppendConfirmed(Frame(5000),-10);
        e.AppendConfirmed(Frame(160),90);
        Assert.True(e.Undo());
        Check(e,Frame(0,H+80));
        Assert.True(e.Undo());
        Check(e,Frame(0));
    }

    [Fact] public void OwnedReferencesRestoreSixJoinsAcrossTileBoundaries()
    {
        var e = new ScrollEngine(W,H);
        e.AppendOwned(Frame(0));
        for (int i = 1; i <= 7; i++) e.AppendOwned(Frame(i*65));
        for (int i = 6; i >= 1; i--)
        {
            Assert.True(e.Undo());
            Check(e,Frame(0,H+i*65));
        }
        Assert.False(e.CanUndo);
    }
}
