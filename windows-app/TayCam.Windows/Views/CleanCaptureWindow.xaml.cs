using System.Windows;
using System.Windows.Input;

namespace TayCam.Windows.Views;

public partial class CleanCaptureWindow : Window
{
    public CleanCaptureWindow(object dataContext)
    {
        InitializeComponent();
        DataContext = dataContext;
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2)
                Close();
            else
                DragMove();
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                Close();
        };
    }
}
