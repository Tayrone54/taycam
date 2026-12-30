using System.ServiceProcess;
using TayCam.Core.Usb;

namespace TayCam.Windows.Services;

public enum AppleServiceStatus
{
    Ready,
    NotInstalled,
    Stopped,
    PortNotResponding,
}

public sealed record AppleServiceReport(AppleServiceStatus Status, string Message)
{
    public bool IsReady => Status == AppleServiceStatus.Ready;
}

/// <summary>
/// Verifica o Apple Mobile Device Service (usbmuxd no Windows): serviço
/// instalado/rodando + porta 27015 respondendo. Nunca trava a UI.
/// </summary>
public static class AppleServiceChecker
{
    public const string ServiceName = "Apple Mobile Device Service";

    public static async Task<AppleServiceReport> CheckAsync(CancellationToken cancellationToken = default)
    {
        ServiceController? service = null;
        try
        {
            service = ServiceController.GetServices()
                .FirstOrDefault(s => s.ServiceName.Equals(ServiceName, StringComparison.OrdinalIgnoreCase)
                                     || s.DisplayName.Equals(ServiceName, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            // Sem permissão para listar serviços: cai para o teste de porta.
        }

        if (service is null)
        {
            // Pode estar instalado com outro registro; a porta é a prova final.
            if (await UsbmuxdClient.IsServicePortRespondingAsync(cancellationToken))
                return new AppleServiceReport(AppleServiceStatus.Ready,
                    "Serviço USB da Apple respondendo na porta 27015.");
            return new AppleServiceReport(AppleServiceStatus.NotInstalled,
                "O serviço USB da Apple não foi encontrado neste PC. Instale o app oficial " +
                "Dispositivos Apple (Apple Devices) ou o iTunes, conecte o iPhone pelo cabo, " +
                "toque em Confiar neste computador e clique em Verificar novamente.");
        }

        using (service)
        {
            if (service.Status != ServiceControllerStatus.Running)
            {
                return new AppleServiceReport(AppleServiceStatus.Stopped,
                    $"O serviço \"{ServiceName}\" está instalado, mas parado (status: {service.Status}). " +
                    "Abra o app Dispositivos Apple/iTunes uma vez ou inicie o serviço em services.msc, " +
                    "depois clique em Verificar novamente.");
            }
        }

        if (!await UsbmuxdClient.IsServicePortRespondingAsync(cancellationToken))
        {
            return new AppleServiceReport(AppleServiceStatus.PortNotResponding,
                "O serviço da Apple está rodando, mas a porta USB 27015 não respondeu. " +
                "Desconecte e reconecte o cabo, desbloqueie o iPhone e clique em Verificar novamente.");
        }

        return new AppleServiceReport(AppleServiceStatus.Ready,
            "Serviço USB da Apple ativo e respondendo.");
    }
}
