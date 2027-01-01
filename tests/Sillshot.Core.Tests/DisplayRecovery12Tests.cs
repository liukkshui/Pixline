using Sillshot.Core;
using Xunit;

public class DisplayRecovery12Tests
{
    [Fact]
    public void WakeBeforeUnlockDoesNotResumeTwice()
    {
        var state = new DisplayRecovery();
        for(int i=0;i<50;i++)
        {
            Assert.True(state.Transition(locked:true));
            Assert.False(state.Transition(sleeping:true));
            Assert.False(state.Transition(sleeping:false));
            Assert.True(state.Blocked);
            Assert.True(state.Transition(locked:false));
            Assert.False(state.Transition(locked:false));
            Assert.False(state.Blocked);
        }
        Assert.Equal(100L,state.Generation);
    }

    [Fact]
    public void RelockInvalidatesPendingResume()
    {
        var state = new DisplayRecovery();
        state.Transition(sleeping:true);
        state.Transition(locked:true);
        Assert.False(state.Transition(locked:false));
        Assert.True(state.Transition(sleeping:false));
        var ticket = state.Generation;
        state.Transition(locked:true);
        Assert.NotEqual(ticket,state.Generation);
    }

    [Theory]
    [InlineData(-1920,-1080,1920,1080,true)]
    [InlineData(-100,-100,101,100,false)]
    [InlineData(-100,-100,100,101,false)]
    [InlineData(-100,-100,0,100,false)]
    public void PhysicalBounds(int x,int y,int w,int h,bool expected) =>
        Assert.Equal(expected,DisplayRecovery.Fits(new(-1920,-1080,1920,1080),new(x,y,w,h)));

    [Fact]
    public void RejectTransientMetrics()
    {
        PixelRect b=new(0,0,1920,1080);
        Assert.False(DisplayRecovery.Valid(b,default,1));
        Assert.False(DisplayRecovery.Valid(b,b,double.NaN));
        Assert.False(DisplayRecovery.Valid(b,new(-1,0,100,100),1));
        Assert.True(DisplayRecovery.Valid(b,new(0,40,1920,1040),1.5));
    }

    [Fact]
    public void DetachedWindowFitsNegativeWorkArea()
    {
        PixelRect work=new(-1920,-1080,1920,1040);
        var fit=DisplayRecovery.Constrain(new(400,0,3000,600),work);
        Assert.Equal(new PixelRect(-1920,-640,1920,600),fit);
        Assert.Equal(fit,DisplayRecovery.Constrain(fit,work));
    }

    [Fact]
    public void ReconnectDoesNotUnlockDesktop()
    {
        var state = new DisplayRecovery();
        Assert.True(state.Transition(disconnected:true));
        Assert.False(state.Transition(locked:true));
        Assert.False(state.Transition(disconnected:false));
        Assert.True(state.Blocked);
        Assert.True(state.Transition(locked:false));
    }

    [Fact]
    public void RetryStops() {
        Assert.Equal(300,DisplayRecovery.RetryMs(1));
        Assert.Equal(2400,DisplayRecovery.RetryMs(4));
        Assert.Equal(0,DisplayRecovery.RetryMs(5));
    }
}
