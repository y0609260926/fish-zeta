using System.Windows.Controls;
using System.Windows.Input;
using Fish.Precursor.EngineRender.ViewModels;

namespace Fish.Precursor.EngineRender.Views;

public partial class WeatherWidgetView : UserControl
{
    public WeatherWidgetView()
    {
        InitializeComponent();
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
