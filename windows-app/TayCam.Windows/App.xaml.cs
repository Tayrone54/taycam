using System.Windows;
using TayCam.Windows.Services;

namespace TayCam.Windows;

public partial class App : System.Windows.Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Argumentos internos do registro da câmera virtual: este processo
        // foi relançado elevado (UAC) pelo próprio TayCam só para registrar
        // ou desregistrar a DLL e sair — sem abrir janela.
        foreach (var argument in e.Args)
        {
            if (argument.Equals(VirtualCameraRegistration.RegisterArgument,
                    StringComparison.OrdinalIgnoreCase)
                || argument.Equals(VirtualCameraRegistration.UnregisterArgument,
                    StringComparison.OrdinalIgnoreCase))
            {
                var exitCode = VirtualCameraRegistration.RunElevatedAction(
                    argument.ToLowerInvariant());
                Shutdown(exitCode);
                return;
            }
        }

        // Valida o FFmpeg já na abertura para avisar cedo se faltar
        // (no build portátil, extrai o FFmpeg embutido na primeira vez).
        FfmpegLoader.EnsureLoaded();

        var settings = AppSettings.Load();
        var startMinimized = settings.StartMinimizedToTray
                             || e.Args.Contains("--minimized", StringComparer.OrdinalIgnoreCase);
        var mainWindow = new MainWindow();
        MainWindow = mainWindow;
        if (startMinimized)
        {
            mainWindow.WindowState = WindowState.Minimized;
            mainWindow.Show();
            mainWindow.Hide();
        }
        else
        {
            mainWindow.Show();
        }
    }
}
