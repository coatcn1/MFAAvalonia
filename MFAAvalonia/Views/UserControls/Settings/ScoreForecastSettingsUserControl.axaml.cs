using System;
using Avalonia.Controls;
using Avalonia.Threading;
using MFAAvalonia.ViewModels.UsersControls.Settings;

namespace MFAAvalonia.Views.UserControls.Settings;

public partial class ScoreForecastSettingsUserControl : UserControl
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMinutes(1) };

    public ScoreForecastSettingsUserControl()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => (DataContext as ScoreForecastSettingsUserControlModel)?.UpdateRemaining();
        AttachedToVisualTree += (_, _) =>
        {
            (DataContext as ScoreForecastSettingsUserControlModel)?.UpdateRemaining();
            if (DataContext is ScoreForecastSettingsUserControlModel model) _ = model.LoadHistoryAsync();
            _timer.Start();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _timer.Stop();
            (DataContext as ScoreForecastSettingsUserControlModel)?.Cancel();
        };
    }
}
