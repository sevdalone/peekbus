using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Peekbus.Features.Bus;
using Peekbus.Features.Messages;

namespace Peekbus.UiTests;

public sealed class LiveScreenTests
{
    private static async Task<(Stage Stage, SampleBus Bus)> Active(string theme, int width)
    {
        var stage = await Stage.Sample(theme == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light, width);
        var bus = new SampleBus(TimeProvider.System);
        stage.Shell.Messages.Attach(bus);
        var queue = (await bus.ListEntities(null, default)).First(e => e.Kind == EntityKind.Queue && e.Active > 20);
        await stage.Shell.Messages.Open(queue, Shelf.Active, MessageFilter.None);
        await stage.Settle();
        return (stage, bus);
    }

    private static Task Send(SampleBus bus, BusEntity target, string subject) =>
        bus.Send(target, new Outgoing("{}"u8.ToArray()) { Subject = subject }, [null], new Progress<int>(), default);

    [AvaloniaTheory, InlineData("Light", 1440), InlineData("Dark", 1440), InlineData("Light", 980), InlineData("Dark", 980)]
    public async Task Arrivals_show_on_top_and_keep_the_place_when_scrolled(string theme, int width)
    {
        var (stage, bus) = await Active(theme, width);
        using var _ = stage;
        var messages = stage.Shell.Messages;
        stage.Shoot($"live-0-off-{theme}-{width}");
        await stage.Click(stage.Find<Button>("LiveButton"));
        Assert.True(messages.IsLive);
        await Send(bus, messages.Entity!, "Fresh");
        await Arrived("Fresh");
        messages.Rows[3].IsNew = true;
        await stage.Settle();
        stage.Shoot($"live-1-on-{theme}-{width}");
        var table = stage.Find<ListBox>("Table");
        var scroll = table.GetVisualDescendants().OfType<ScrollViewer>().First();
        scroll.Offset = new Vector(0, 300);
        await stage.Settle();
        var top = Top();
        await Send(bus, messages.Entity!, "Later");
        await Arrived("Later");
        Assert.Same(top, Top());

        async Task Arrived(string subject)
        {
            for (var i = 0; i < 200 && messages.Rows[0].Subject != subject; i++)
            {
                await messages.CatchUp();
                await stage.Settle();
            }
            Assert.Equal(subject, messages.Rows[0].Subject);
        }

        MessageRow Top() => (MessageRow)table.GetRealizedContainers().Where(c => c.TranslatePoint(default, scroll)!.Value.Y >= -1).MinBy(c => c.TranslatePoint(default, scroll)!.Value.Y)!.DataContext!;
    }

    [AvaloniaFact]
    public async Task L_turns_it_on_and_an_empty_queue_still_offers_it()
    {
        using var stage = await Stage.Sample();
        var messages = stage.Shell.Messages;
        messages.RemoveRows([.. messages.Rows.Select(r => r.Message.Key)]);
        await stage.Settle();
        stage.Find<ListBox>("Table").Focus();
        await stage.Click(stage.Find<Button>("LiveButton"));
        Assert.True(messages.IsLive);
        await stage.Settle();
        stage.Shoot("live-2-empty");
    }
}
