using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using TayCam.Core.Diagnostics;
using TayCam.Core.VirtualCamera;

namespace TayCam.Windows.Services;

public enum VirtualCameraRegistrationState
{
    NotRegistered,
    Registered,
    NeedsRepair,
}

public sealed record VirtualCameraStatusInfo(
    VirtualCameraRegistrationState State, string Detail)
{
    public string Label => State switch
    {
        VirtualCameraRegistrationState.Registered => "Registrada",
        VirtualCameraRegistrationState.NeedsRepair => "Requer reparo",
        _ => "Não registrada",
    };
}

public sealed record VirtualCameraActionResult(bool Success, string Message);

/// <summary>
/// Registro da câmera virtual DirectShow "TayCam" no sistema.
///
/// Status (sem elevação): confere HKCR\CLSID\{guid}\InprocServer32, a
/// existência do arquivo da DLL apontado e a presença na categoria de
/// captura (CLSID_VideoInputDeviceCategory\Instance\{guid}).
///
/// Registrar/desregistrar pede UAC só no clique: o próprio executável é
/// relançado elevado com --register-virtual-camera /
/// --unregister-virtual-camera. O processo elevado copia a DLL embutida
/// para %ProgramData%\TayCam\VirtualCamera\ e chama
/// DllRegisterServer/DllUnregisterServer da própria DLL; desregistrar
/// também remove as chaves e apaga a pasta (limpeza completa). O resultado
/// volta por código de saída + arquivo de mensagem em
/// %LOCALAPPDATA%\TayCam\virtual-camera-result.txt. UAC recusado é
/// mensagem clara, não crash. Nada disso roda sem o clique do usuário;
/// o Modo Zero-Admin (janela limpa) não toca o registro.
/// </summary>
public static class VirtualCameraRegistration
{
    public const string RegisterArgument = "--register-virtual-camera";
    public const string UnregisterArgument = "--unregister-virtual-camera";

    private const string CaptureCategoryClsid =
        "{860BB310-5D01-11D0-BD3B-00A0C911CE86}"; // CLSID_VideoInputDeviceCategory

    public static string InstalledDllDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "TayCam", "VirtualCamera");

    // Nome versionado: atualizar grava um arquivo novo em vez de brigar
    // com a DLL antiga carregada no OBS/Discord/navegador. O registro
    // passa a apontar para a nova; aplicativos já abertos seguem com a
    // antiga até serem reabertos.
    public static string InstalledDllPath =>
        Path.Combine(InstalledDllDirectory, "TayCamVirtualCamera-v0.1.1.dll");

    private static string LegacyDllPath =>
        Path.Combine(InstalledDllDirectory, "TayCamVirtualCamera.dll");

    private static string ResultFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TayCam", "virtual-camera-result.txt");

    // ---- Status (leitura, sem UAC) ----

    public static VirtualCameraStatusInfo GetStatus()
    {
        string? dllPath = null;
        try
        {
            using var inproc = Registry.ClassesRoot.OpenSubKey(
                $@"CLSID\{SharedFrameLayout.FilterClsid}\InprocServer32");
            dllPath = inproc?.GetValue(null) as string;
        }
        catch
        {
            // Registro ilegível conta como não registrada/reparo abaixo.
        }

        if (string.IsNullOrWhiteSpace(dllPath))
        {
            return new VirtualCameraStatusInfo(
                VirtualCameraRegistrationState.NotRegistered,
                "A câmera \"TayCam\" ainda não está registrada no Windows. " +
                "Clique em \"Registrar Câmera Virtual\" (pede confirmação " +
                "de administrador uma vez) ou use o Modo Zero-Admin.");
        }
        if (!string.Equals(dllPath, InstalledDllPath,
                StringComparison.OrdinalIgnoreCase))
        {
            return new VirtualCameraStatusInfo(
                VirtualCameraRegistrationState.NeedsRepair,
                "A câmera registrada é de uma versão anterior " +
                $"({dllPath}). Feche o OBS/Discord/navegador que estejam " +
                "usando a TayCam e clique em \"Registrar Câmera Virtual\" " +
                "para atualizar a DLL.");
        }
        if (!File.Exists(dllPath))
        {
            return new VirtualCameraStatusInfo(
                VirtualCameraRegistrationState.NeedsRepair,
                $"O registro aponta para {dllPath}, mas o arquivo não " +
                "existe. Clique em \"Registrar Câmera Virtual\" para reparar.");
        }

        var inCaptureCategory = false;
        try
        {
            using var instance = Registry.ClassesRoot.OpenSubKey(
                $@"CLSID\{CaptureCategoryClsid}\Instance\{SharedFrameLayout.FilterClsid}");
            inCaptureCategory = instance is not null;
        }
        catch
        {
            inCaptureCategory = false;
        }
        if (!inCaptureCategory)
        {
            return new VirtualCameraStatusInfo(
                VirtualCameraRegistrationState.NeedsRepair,
                "A DLL está registrada, mas a câmera não aparece na " +
                "categoria de captura do Windows. Clique em \"Registrar " +
                "Câmera Virtual\" para reparar.");
        }

        return new VirtualCameraStatusInfo(
            VirtualCameraRegistrationState.Registered,
            $"\"TayCam\" registrada ({dllPath}). Escolha TayCam como câmera " +
            "no Discord/Zoom/Meet/Chrome/Edge/Teams/OBS.");
    }

    // ---- Ações com UAC (processo normal relança o próprio exe elevado) ----

    public static Task<VirtualCameraActionResult> RegisterAsync(FileLogger log) =>
        RunElevatedAsync(RegisterArgument, "registrar", log);

    public static Task<VirtualCameraActionResult> UnregisterAsync(FileLogger log) =>
        RunElevatedAsync(UnregisterArgument, "desregistrar", log);

    private static async Task<VirtualCameraActionResult> RunElevatedAsync(
        string argument, string verb, FileLogger log)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath))
            return new VirtualCameraActionResult(false,
                "Não consegui localizar o executável do TayCam para relançar " +
                $"elevado e {verb} a câmera virtual.");
        try
        {
            if (File.Exists(ResultFilePath))
                File.Delete(ResultFilePath);
        }
        catch
        {
            // Resultado antigo ilegível não impede a ação.
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = argument,
            UseShellExecute = true,
            Verb = "runas", // UAC só neste clique
        };
        Process process;
        try
        {
            process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Process.Start retornou null.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // ERROR_CANCELLED: usuário clicou "Não" no UAC.
            return new VirtualCameraActionResult(false,
                $"Registro cancelado: a confirmação de administrador (UAC) " +
                $"foi recusada, então nada foi alterado. Para {verb}, clique " +
                "de novo e confirme. O Modo Zero-Admin funciona sem isso.");
        }
        catch (Exception ex)
        {
            log.Error($"Falha ao relançar elevado para {verb} a câmera virtual", ex);
            return new VirtualCameraActionResult(false,
                $"Não consegui iniciar o processo elevado para {verb}: {ex.Message}");
        }

        using (process)
        {
            await process.WaitForExitAsync();
            var message = ReadResultFile();
            if (process.ExitCode == 0)
            {
                return new VirtualCameraActionResult(true,
                    message ?? (argument == RegisterArgument
                        ? "Câmera virtual \"TayCam\" registrada."
                        : "Câmera virtual desregistrada e arquivos removidos."));
            }
            return new VirtualCameraActionResult(false,
                message ?? $"O processo elevado terminou com código " +
                           $"{process.ExitCode} ao {verb} a câmera virtual.");
        }
    }

    private static string? ReadResultFile()
    {
        try
        {
            return File.Exists(ResultFilePath)
                ? File.ReadAllText(ResultFilePath).Trim()
                : null;
        }
        catch
        {
            return null;
        }
    }

    // ---- Lado elevado (chamado pelo App com o argumento interno) ----

    /// <summary>Executa registrar/desregistrar já elevado; devolve o código de saída.</summary>
    public static int RunElevatedAction(string argument)
    {
        var (exitCode, message) = argument == RegisterArgument
            ? RegisterElevated()
            : UnregisterElevated();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ResultFilePath)!);
            File.WriteAllText(ResultFilePath, message);
        }
        catch
        {
            // Sem arquivo de resultado, a UI usa o código de saída.
        }
        return exitCode;
    }

    private static (int ExitCode, string Message) RegisterElevated()
    {
        var extractError = EmbeddedNatives.ExtractVirtualCameraDll(InstalledDllPath);
        if (extractError is not null)
            return (2, extractError);

        var hr = CallDllEntryPoint(InstalledDllPath, "DllRegisterServer");
        if (hr != 0)
        {
            return (3, "DllRegisterServer falhou " +
                       $"(HRESULT 0x{hr:X8}). Tente fechar os aplicativos que " +
                       "usam câmera e registrar de novo.");
        }
        var status = GetStatus();
        if (status.State != VirtualCameraRegistrationState.Registered)
            return (3, "O registro terminou, mas a conferência falhou: " +
                       status.Detail);
        return (0, "Câmera virtual \"TayCam\" registrada. Escolha TayCam " +
                   "como câmera no Discord/Zoom/Meet/Chrome/Edge/Teams/OBS. " +
                   "Se o OBS (ou outro aplicativo) já estava aberto usando " +
                   "a TayCam, feche e reabra para carregar a DLL nova.");
    }

    private static (int ExitCode, string Message) UnregisterElevated()
    {
        var problems = new List<string>();

        // 1) DllUnregisterServer da DLL instalada, atual ou antiga
        //    (remove COM + categoria).
        var dllPath = File.Exists(InstalledDllPath) ? InstalledDllPath
            : File.Exists(LegacyDllPath) ? LegacyDllPath : null;
        if (dllPath is not null)
        {
            var hr = CallDllEntryPoint(dllPath, "DllUnregisterServer");
            if (hr != 0)
                problems.Add($"DllUnregisterServer retornou 0x{hr:X8}");
        }

        // 2) Limpeza manual das chaves nossas (cobre DLL ausente/registro
        //    parcial). Só as chaves do CLSID do TayCam são tocadas.
        try
        {
            Registry.ClassesRoot.DeleteSubKeyTree(
                $@"CLSID\{CaptureCategoryClsid}\Instance\{SharedFrameLayout.FilterClsid}",
                throwOnMissingSubKey: false);
            Registry.ClassesRoot.DeleteSubKeyTree(
                $@"CLSID\{SharedFrameLayout.FilterClsid}",
                throwOnMissingSubKey: false);
        }
        catch (Exception ex)
        {
            problems.Add($"limpeza do registro: {ex.Message}");
        }

        // 3) Apaga os arquivos instalados.
        try
        {
            if (Directory.Exists(InstalledDllDirectory))
                Directory.Delete(InstalledDllDirectory, recursive: true);
        }
        catch (Exception ex)
        {
            problems.Add(
                "não consegui apagar " + InstalledDllDirectory +
                $" ({ex.Message}). Feche o OBS e os aplicativos que usam " +
                "a câmera TayCam (Discord, Zoom, Meet, navegador) e " +
                "desregistre de novo para limpar os arquivos.");
        }

        if (problems.Count > 0)
        {
            return (4, "Desregistro parcial: " + string.Join("; ", problems) + ".");
        }
        return (0, "Câmera virtual desregistrada e arquivos removidos. " +
                   "O Modo Zero-Admin continua disponível sem registro.");
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DllEntryPoint();

    private static int CallDllEntryPoint(string dllPath, string entryPoint)
    {
        var module = LoadLibraryW(dllPath);
        if (module == IntPtr.Zero)
            return Marshal.GetHRForLastWin32Error();
        try
        {
            var address = GetProcAddress(module, entryPoint);
            if (address == IntPtr.Zero)
                return Marshal.GetHRForLastWin32Error();
            var function = Marshal.GetDelegateForFunctionPointer<DllEntryPoint>(address);
            return function();
        }
        finally
        {
            FreeLibrary(module);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string fileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string procName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(IntPtr module);
}
