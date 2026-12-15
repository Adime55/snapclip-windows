using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using SnapClip.App.Native;

namespace SnapClip.App.UI;

public partial class ScreenToastWindow : Window
{
    private static ScreenToastWindow? _instance;
    private readonly DispatcherTimer _hideTimer;

    public ScreenToastWindow()
    {
        InitializeComponent();
        _hideTimer = new DispatcherTimer();
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            Hide();
        };
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.MakeToolWindowClickThrough(hwnd, clickThrough: true, noActivate: true);
            Win32Interop.ExcludeFromScreenCapture(hwnd);
        };
    }

    public static void ShowToast(string message, double durationSec = 1.4)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            _instance ??= new ScreenToastWindow();
            _instance.MessageText.Text = message;
            _instance.UpdateLayout();

            var work = SystemParameters.WorkArea;
            _instance.Show();
            _instance.Left = work.Left + (work.Width - _instance.ActualWidth) / 2.0;
            _instance.Top = work.Top + 26;

            _instance._hideTimer.Stop();
            _instance._hideTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(durationSec, 0.5, 4.0));
            _instance._hideTimer.Start();
        });
    }
}
