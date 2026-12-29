using Sillshot.Core;
using Xunit;

public class PegThumbnailTests
{
    [Fact] public void AllCardsShareTheSameFrame()
    {
        foreach (var (w,h) in new[]{ (16,9),(40,30),(400,12000),(7680,1080),(300,100) })
        {
            var card = PegThumbnail.Fit(w,h,200,90);
            Assert.Equal(160d,card.Width);
            Assert.Equal(90d,card.Height);
        }
        Assert.Equal(PegCrop.None,PegThumbnail.Fit(1920,1080,200,90).Crop);
    }

    [Fact] public void OrdinaryCropsStartCenteredWithoutSpecialBadges()
    {
        var v = PegThumbnail.Fit(100,200,200,90);
        var x = PegThumbnail.Fit(300,100,200,90);
        Assert.True(v.Vertical && !x.Vertical && !v.IsSpecial && !x.IsSpecial);
        Assert.Equal(.5,v.Rest);
        Assert.Equal(.5,x.Rest);
        Assert.Equal(9d/32,v.Fraction);
        Assert.Equal(16d/27,x.Fraction);
        Assert.Equal(1d,v.Progress(0,90));
        Assert.Equal(1d,x.Progress(160,0));
    }

    [Fact] public void TallCardsUseTheConfiguredHeightAndVerticalDeadZones()
    {
        var card = PegThumbnail.Fit(400,12000,200,88);
        Assert.Equal(PegCrop.Tall,card.Crop);
        Assert.Equal(88d,card.Height);
        Assert.Equal(0d,card.Rest);
        Assert.Equal(9d/480,card.Fraction);
        Assert.Equal(0d,card.Progress(72,6));
        Assert.Equal(1d,card.Progress(2,82));
        Assert.True(Math.Abs(card.Progress(0,44)-.5)<.00001);
    }

    [Fact] public void WideCardsRespectWidthLimitAndUseHorizontalMotion()
    {
        var card = PegThumbnail.Fit(7680,1080,200,160);
        Assert.Equal(PegCrop.Wide,card.Crop);
        Assert.Equal(200d,card.Width);
        Assert.Equal(112.5,card.Height);
        Assert.Equal(.25,card.Fraction);
        Assert.Equal(0d,card.Progress(0,112));
        Assert.Equal(1d,card.Progress(196,0));
    }

    [Fact] public void SpecialCardsReachBothEndsEarlyAndResistSmallReversals()
    {
        foreach (var card in new[]{ PegThumbnail.Fit(400,12000,200,88), PegThumbnail.Fit(7680,1080,200,88) })
        {
            double At(double t,double? prior = null) => card.Vertical
                ? card.Progress(0,t*card.Height,prior) : card.Progress(t*card.Width,0,prior);
            Assert.Equal(0d,At(.20));
            Assert.Equal(1d,At(.80));
            Assert.Equal(.5,At(.50));
            Assert.Equal(1d,At(.785,1));
            Assert.Equal(0d,At(.215,0));
            Assert.True(At(.76,1)<1 && At(.24,0)>0);
            Assert.True(At(.80)-At(.76)<At(.54)-At(.50));
            for(int i=1;i<=100;i++)
            {
                double t = i/100d;
                Assert.True(At(t)>=At((i-1)/100d));
                Assert.True(Math.Abs(At(t)+At(1-t)-1)<1e-9);
            }
        }
    }

    [Fact] public void OrdinaryCropsKeepTheirOriginalTravel()
    {
        var card = PegThumbnail.Fit(400,300,200,100);
        Assert.True(card.Progress(0,80,1)<1);
        Assert.True(card.Progress(0,20,0)>0);
    }
}
