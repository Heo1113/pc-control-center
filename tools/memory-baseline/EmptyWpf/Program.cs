using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace EmptyWpf;

/// <summary>
/// The smallest program shaped like IRON: one WPF window (shown, or never shown with --tray), a notification area icon and
/// a one-second timer that changes one text. Whatever it uses is the floor that any WPF version of IRON starts from.
/// </summary>
public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        var tray = args.Contains("--tray");
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var text = new TextBlock { Margin = new Thickness(24), FontSize = 18 };
        var window = new Window { Title = "Empty WPF baseline", Width = 640, Height = 400, Content = text };
        using var icon = new Forms.NotifyIcon { Icon = System.Drawing.SystemIcons.Application, Text = "Empty WPF baseline", Visible = true };
        var ticks = 0;
        var timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal, (_, _) =>
        {
            ticks++;
            text.Text = $"tick {ticks}";
            icon.Text = $"Empty WPF baseline · {ticks}";
        }, app.Dispatcher);
        timer.Start();
        if (!tray)
        {
            window.Show();
        }

        app.Run();
    }
}
