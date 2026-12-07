using System.Windows;
using System.Windows.Controls;

namespace RadioBroadcaster;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // długie, zawinięte podpowiedzi muszą być na ekranie dłużej niż domyślne 5 s
        ToolTipService.ShowDurationProperty.OverrideMetadata(typeof(DependencyObject), new FrameworkPropertyMetadata(30000));
        base.OnStartup(e);
    }
}
