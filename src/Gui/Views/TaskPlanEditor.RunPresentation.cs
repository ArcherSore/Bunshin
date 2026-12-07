using System.Windows;
using System.Windows.Automation;

namespace Gui.Views;

public sealed partial class TaskPlanEditor
{
    // Start and Stop act for the Active Configuration, so they follow PlanAction while another configuration runs.
    internal void ApplyRunPresentation(RuntimeControlState state, RunProgressView? progress, string? startBlocker)
    {
        var action = state.PlanAction ?? state.Action;
        var stopping = progress is { Active: true }
            || action is RuntimeAction.Stop or RuntimeAction.InProgress { Kind: ProgressKind.StoppingRun };
        var projectLoaded = Project is not null;
        PlanActions.Visibility = projectLoaded || stopping ? Visibility.Visible : Visibility.Collapsed;
        UpdateAddTaskButton();
        StartPlanButton.Visibility = stopping ? Visibility.Collapsed : Visibility.Visible;
        StopPlanButton.Visibility = stopping ? Visibility.Visible : Visibility.Collapsed;
        StartPlanButton.IsEnabled = action is RuntimeAction.Start { Enabled: true }
            or RuntimeAction.Retry { Enabled: true }
            || action is RuntimeAction.Prepare { Enabled: true }
                && Project?.EnabledItems.Count > 0 && startBlocker is null;
        StopPlanButton.IsEnabled = action is RuntimeAction.Stop { Enabled: true };
        StartPlanButton.ToolTip = startBlocker;
        AutomationProperties.SetHelpText(StartPlanButton, startBlocker ?? string.Empty);
    }
}
