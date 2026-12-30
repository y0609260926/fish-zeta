using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Fish.Precursor.EngineRender.ViewModels;

namespace Fish.Precursor.EngineRender.Views;

public partial class WeatherWidgetView : UserControl
{
    private WeatherWidgetViewModel? _boundVm;

    public WeatherWidgetView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += (_, _) => DetachVm();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        DetachVm();
        if (e.NewValue is WeatherWidgetViewModel vm)
        {
            _boundVm = vm;
            _boundVm.PropertyChanged += OnVmPropertyChanged;
        }
    }

    private void DetachVm()
    {
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnVmPropertyChanged;
            _boundVm = null;
        }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WeatherWidgetViewModel.IsSearchOpen) && _boundVm?.IsSearchOpen == true)
        {
            AnimateSearchEntrance();
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                CitySearchBox.Focus();
                Keyboard.Focus(CitySearchBox);
                CitySearchBox.SelectAll();
            });
        }
    }

    private void AnimateSearchEntrance()
    {
        WidgetMotion.FadeIn(CitySearchOverlay, fromOpacity: 0.0, durationMs: WidgetMotion.FastDurationMs);
    }

    private void CitySearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is WeatherWidgetViewModel vm)
        {
            vm.SearchCitiesCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && DataContext is WeatherWidgetViewModel vmEsc)
        {
            vmEsc.ToggleSearchCommand.Execute(null);
            e.Handled = true;
        }
    }
}
