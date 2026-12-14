using System.Windows.Controls;

namespace Iron.App.Views;

public partial class SettingsView : UserControl
{
    public SettingsView() => InitializeComponent();

    private void OnExpanded(object sender, System.Windows.RoutedEventArgs e)
    {
        if (sender is Expander section)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded,
                () => section.BringIntoView(new System.Windows.Rect(0, 0, 1, 80)));
        }
    }
}
