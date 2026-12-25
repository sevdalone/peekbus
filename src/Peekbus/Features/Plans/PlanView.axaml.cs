using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Peekbus.Features.Plans;

public sealed partial class PlanView : UserControl
{
    private const int ReadFirst = 800;
    private long _acceptsKeysFrom;

    public PlanView()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, (_, key) => key.Handled |= key.Key is Key.Enter or Key.Space && Environment.TickCount64 < _acceptsKeysFrom, RoutingStrategies.Tunnel);
        CountBox.KeyDown += (_, key) =>
        {
            if (key.Key != Key.Enter || DataContext is not PlanViewModel plan || !plan.RunCommand.CanExecute(null)) return;
            key.Handled = true;
            plan.RunCommand.Execute(null);
        };
        DataContextChanged += (_, _) =>
        {
            if (DataContext is not PlanViewModel plan) return;
            if (plan is { TakesFocus: true, Plan.NeedsTypedCount: false }) _acceptsKeysFrom = Environment.TickCount64 + ReadFirst;
            if (plan.TakesFocus) Dispatcher.UIThread.Post(() =>
            {
                if (plan.Plan.NeedsTypedCount) CountBox.Focus();
                else if (plan.Plan.Action == PlanAction.Delete) CancelButton.Focus();
                else RunButton.Focus();
            }, DispatcherPriority.Loaded);
            plan.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(PlanViewModel.IsRunning) && !plan.IsRunning) Dispatcher.UIThread.Post(() => DoneButton.Focus(), DispatcherPriority.Loaded);
            };
        };
    }
}
