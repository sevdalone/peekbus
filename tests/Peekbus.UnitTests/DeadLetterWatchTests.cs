using Peekbus.Features.Alerts;
using Peekbus.Features.Bus;

namespace Peekbus.UnitTests;

public sealed class DeadLetterWatchTests
{
    private static BusEntity Queue(string name, long dead) => new(EntityKind.Queue, name) { DeadLetters = dead };

    private static DeadLetterWatch Watch(int least, params BusEntity[] first)
    {
        var watch = new DeadLetterWatch();
        watch.Start(least);
        Assert.False(watch.Read(first));
        return watch;
    }

    [Fact]
    public void WhatWasThereAtTheStartIsNotNew()
    {
        var watch = Watch(1, Queue("refunds", 500));
        Assert.False(watch.Read([Queue("refunds", 500)]));
        Assert.Null(watch.Alert);
    }

    [Fact]
    public void ASlowTrickleAddsUp()
    {
        var watch = Watch(10, Queue("refunds", 5));
        Assert.False(watch.Read([Queue("refunds", 9)]));
        Assert.False(watch.Read([Queue("refunds", 14)]));
        Assert.True(watch.Read([Queue("refunds", 15)]));
        Assert.Equal("10 new dead letters in refunds.", watch.Alert!.Text);
        Assert.False(watch.Read([Queue("refunds", 16)]));
        Assert.True(watch.Read([Queue("refunds", 30)]));
        Assert.Equal(25, watch.Alert!.Total);
    }

    [Fact]
    public void AClearedQueueStartsAgainFromItsNewCount()
    {
        var watch = Watch(10, Queue("refunds", 50));
        Assert.False(watch.Read([Queue("refunds", 0)]));
        Assert.True(watch.Read([Queue("refunds", 10)]));
        Assert.False(watch.Read([Queue("refunds", 0)]));
        Assert.False(watch.Read([Queue("refunds", 0)]));
        Assert.Null(watch.Alert);
    }

    [Fact]
    public void ACountThatDipsWhileMessagesAreReadIsNotNew()
    {
        var watch = Watch(10, Queue("refunds", 60));
        Assert.False(watch.Read([Queue("refunds", 28)]));
        Assert.False(watch.Read([Queue("refunds", 60)]));
        Assert.False(watch.Read([Queue("refunds", 28)]));
        Assert.False(watch.Read([Queue("refunds", 60)]));
        Assert.True(watch.Read([Queue("refunds", 70)]));
        Assert.Equal(10, watch.Alert!.Total);
    }

    [Fact]
    public void SeveralQueuesShareOneAlertWithTheWorstFirst()
    {
        var watch = Watch(1, Queue("refunds", 0), Queue("orders", 0), Queue("mail", 0));
        Assert.True(watch.Read([Queue("refunds", 1), Queue("orders", 120), Queue("mail", 2)]));
        Assert.Equal("120 new dead letters in orders and 3 in 2 other places.", watch.Alert!.Text);
        watch.Seen("orders");
        Assert.Equal("2 new dead letters in mail and 1 in refunds.", watch.Alert!.Text);
        watch.Dismiss();
        Assert.Null(watch.Alert);
    }

    [Fact]
    public void ANewQueueCountsFromZeroAndARemovedOneIsForgotten()
    {
        var watch = Watch(10, Queue("orders", 0));
        Assert.True(watch.Read([Queue("orders", 0), Queue("refunds", 10)]));
        Assert.False(watch.Read([Queue("orders", 0)]));
        Assert.Null(watch.Alert);
    }

    [Fact]
    public void NothingIsSaidWhileItIsOffAndOldOnesStayQuietAfterwards()
    {
        var watch = Watch(0, Queue("refunds", 0));
        Assert.False(watch.Read([Queue("refunds", 100)]));
        watch.Start(10);
        Assert.False(watch.Read([Queue("refunds", 105)]));
        Assert.True(watch.Read([Queue("refunds", 110)]));
        watch.Forget();
        Assert.False(watch.Read([Queue("refunds", 900)]));
    }
}
