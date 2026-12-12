using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace SudoMcp.Tray;

public partial class PassWindow : Window
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(4);
    readonly DispatcherTimer timer = new() { Interval = Lifetime };
    public PassWindow(GrantVm grant)
    {
        InitializeComponent();
        Language = L.Xml;
        DataContext = grant;
        Loaded += (_, _) =>
        {
            var area = Forms.Screen.FromPoint(Forms.Cursor.Position).WorkingArea;
            if (PresentationSource.FromVisual(this)?.CompositionTarget is { } target)
            {
                var corner = target.TransformFromDevice.Transform(new Point(area.Right, area.Bottom));
                Left = corner.X - ActualWidth - 16;
                Top = corner.Y - ActualHeight - 16;
            }
            if (SystemParameters.ClientAreaAnimation)
                progress.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 0, Lifetime));
            timer.Start();
        };
        timer.Tick += (_, _) => Close();
        Closed += (_, _) => { timer.Stop(); DataContext = null; };
        MouseLeftButtonUp += (_, _) => Close();
    }
}
