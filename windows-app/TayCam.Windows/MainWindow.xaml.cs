using System.Windows;
using TayCam.Windows.ViewModels;
using TayCam.Windows.Views;
using WinForms = System.Windows.Forms;

namespace TayCam.Windows;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = new();
    private readonly WinForms.NotifyIcon _trayIcon;
    private CleanCaptureWindow? _cleanCaptureWindow;
    private bool _reallyClose;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _viewModel;
        _viewModel.CleanCaptureRequested += OpenCleanCapture;

        _trayIcon = new WinForms.NotifyIcon
        {
            Text = "TayCam v0.1.1",
            Icon = System.Drawing.SystemIcons.Application,
            Visible = true,
        };
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Abrir TayCam", null, (_, _) => ShowFromTray());
        menu.Items.Add("Sair", null, (_, _) =>
        {
            _reallyClose = true;
            Close();
        });
        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => ShowFromTray();

        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
                Hide();
        };
        Closing += (_, e) =>
        {
            if (!_reallyClose && _viewModel.StartMinimized)
            {
                // Com "iniciar na bandeja" ligado, fechar só minimiza para a bandeja.
                e.Cancel = true;
                Hide();
                return;
            }
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _cleanCaptureWindow?.Close();
            _viewModel.Dispose();
        };
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void OpenCleanCapture()
    {
        if (_cleanCaptureWindow is { IsVisible: true })
        {
            _cleanCaptureWindow.Activate();
            return;
        }
        _cleanCaptureWindow = new CleanCaptureWindow(_viewModel);
        _cleanCaptureWindow.Closed += (_, _) => _cleanCaptureWindow = null;
        _cleanCaptureWindow.Show();
    }
}
