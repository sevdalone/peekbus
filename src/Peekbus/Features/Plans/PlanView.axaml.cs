using Avalonia.Controls;
using Avalonia.Threading;

namespace Peekbus.Features.Plans;

public sealed partial class PlanView : UserControl
{
    public PlanView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is not PlanViewModel plan) return;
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
