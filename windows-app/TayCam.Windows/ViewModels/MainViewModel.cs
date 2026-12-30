using System.Collections.ObjectModel;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TayCam.Core.Diagnostics;
using TayCam.Core.Discovery;
using TayCam.Core.Models;
using TayCam.Core.Profiles;
using TayCam.Core.Protocol;
using TayCam.Core.Usb;
using TayCam.Windows.Services;

namespace TayCam.Windows.ViewModels;

public sealed record ResolutionOption(int Width, int Height)
{
    public string Label => $"{Width}×{Height}";
    public override string ToString() => Label;
}

public sealed class MainViewModel : ViewModelBase, IDisposable
{
    private readonly FileLogger _log = FileLogger.Default();
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly ProfileStore _profileStore = new(ProfileStore.DefaultPath);
    private readonly FfmpegDecoder _decoder;
    private readonly WaveOutAudio _audio;
    private readonly DispatcherTimer _telemetryTimer;
    private readonly DispatcherTimer _patchTimer;

    private TayCamSession? _session;
    private CameraState? _state;
    private Capabilities? _capabilities;
    private bool _applyingRemote;
    private bool _userDisconnected;
    private CancellationTokenSource? _reconnectCts;
    private CameraStatePatch? _pendingPatch;
    private CameraProfile? _pendingProfile;
    private long _lastDroppedTotal;
    private DateTime _lastCongestionAt = DateTime.MinValue;
    private SharedFramePublisher? _framePublisher;
    private bool _publisherErrorLogged;
    private int _telemetryTicks;
    private bool _virtualCameraActionRunning;

    public MainViewModel()
    {
        _decoder = new FfmpegDecoder(_log);
        _audio = new WaveOutAudio(_log)
        {
            Volume = _settings.AudioVolume,
            Muted = _settings.AudioMuted,
        };
        _decoder.FrameDecoded += OnFrameDecoded;
        _decoder.Nv12FrameDecoded += OnNv12FrameDecoded;
        _virtualCameraEnabled = _settings.VirtualCameraEnabled;
        _decoder.ActivePathChanged += label =>
            System.Windows.Application.Current?.Dispatcher.Invoke(() => DecoderPath = label);
        _decoder.DecoderError += message =>
            System.Windows.Application.Current?.Dispatcher.Invoke(() => ShowError(message));
        _decoder.KeyframeNeeded += () =>
        {
            if (_session is not null)
                _ = _session.RequestKeyframeAsync();
        };

        if (!_decoder.IsFfmpegAvailable)
            FfmpegWarning = _decoder.FfmpegError;

        Profiles = new ObservableCollection<CameraProfile>(_profileStore.Load());
        SelectedProfile = Profiles.FirstOrDefault();
        _isWifiTransport = _settings.LastTransport != "usb";
        _host = _settings.LastHost;
        _startMinimized = _settings.StartMinimizedToTray;
        _autoReconnect = _settings.AutoReconnect;
        _audioVolume = _settings.AudioVolume;
        _audioMuted = _settings.AudioMuted;

        DiscoverCommand = new AsyncRelayCommand(_ => DiscoverAsync());
        CheckAppleServiceCommand = new AsyncRelayCommand(_ => CheckAppleServiceAsync());
        ConnectCommand = new AsyncRelayCommand(_ => ConnectAsync(), _ => !IsConnected && !IsConnecting);
        DisconnectCommand = new AsyncRelayCommand(_ => DisconnectAsync(), _ => IsConnected || IsConnecting);
        ReconnectCommand = new AsyncRelayCommand(async _ =>
        {
            await DisconnectAsync();
            await ConnectAsync();
        });
        ApplyQrCommand = new RelayCommand(_ => ApplyQrText());
        ReduceBitrateCommand = new RelayCommand(_ =>
        {
            if (_state is null) return;
            var reduced = Math.Max(TayCamConstants.MinBitrateBps, (int)(_state.BitrateBps * 0.75));
            QueuePatch(new CameraStatePatch { BitrateBps = reduced }, immediate: true);
            CongestionVisible = false;
        });
        ApplyProfileCommand = new RelayCommand(_ => ApplySelectedProfile());
        SaveProfileCommand = new RelayCommand(_ => SaveCurrentAsProfile());
        DeleteProfileCommand = new RelayCommand(_ => DeleteSelectedProfile());
        DismissErrorCommand = new RelayCommand(_ => ErrorMessage = null);
        OpenCleanCaptureCommand = new RelayCommand(_ => CleanCaptureRequested?.Invoke());
        RegisterVirtualCameraCommand =
            new AsyncRelayCommand(_ => RegisterVirtualCameraAsync());
        UnregisterVirtualCameraCommand =
            new AsyncRelayCommand(_ => UnregisterVirtualCameraAsync());
        RefreshVirtualCameraCommand =
            new RelayCommand(_ => RefreshVirtualCameraStatus());
        RefreshVirtualCameraStatus();

        _patchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _patchTimer.Tick += async (_, _) =>
        {
            _patchTimer.Stop();
            await FlushPendingPatchAsync();
        };

        _telemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _telemetryTimer.Tick += (_, _) => UpdateTelemetry();
        _telemetryTimer.Start();

        _log.Info("TayCam Windows iniciado.");
        _ = CheckAppleServiceAsync();
    }

    public event Action? CleanCaptureRequested;

    // ---- Comandos ----
    public AsyncRelayCommand DiscoverCommand { get; }
    public AsyncRelayCommand CheckAppleServiceCommand { get; }
    public AsyncRelayCommand ConnectCommand { get; }
    public AsyncRelayCommand DisconnectCommand { get; }
    public AsyncRelayCommand ReconnectCommand { get; }
    public RelayCommand ApplyQrCommand { get; }
    public RelayCommand ReduceBitrateCommand { get; }
    public RelayCommand ApplyProfileCommand { get; }
    public RelayCommand SaveProfileCommand { get; }
    public RelayCommand DeleteProfileCommand { get; }
    public RelayCommand DismissErrorCommand { get; }
    public RelayCommand OpenCleanCaptureCommand { get; }
    public AsyncRelayCommand RegisterVirtualCameraCommand { get; }
    public AsyncRelayCommand UnregisterVirtualCameraCommand { get; }
    public RelayCommand RefreshVirtualCameraCommand { get; }

    // ---- Conexão ----
    private bool _isWifiTransport = true;
    public bool IsWifiTransport
    {
        get => _isWifiTransport;
        set
        {
            if (SetProperty(ref _isWifiTransport, value))
            {
                RaisePropertyChanged(nameof(IsUsbTransport));
                RaisePropertyChanged(nameof(AppleBannerVisible));
                if (!value)
                    _ = CheckAppleServiceAsync();
            }
        }
    }

    public bool IsUsbTransport
    {
        get => !_isWifiTransport;
        set => IsWifiTransport = !value;
    }

    private string _host = "";
    public string Host { get => _host; set => SetProperty(ref _host, value); }

    private int _port = TayCamConstants.IPhoneTcpPort;
    public int Port { get => _port; set => SetProperty(ref _port, value); }

    private string _pairingCode = "";
    public string PairingCode { get => _pairingCode; set => SetProperty(ref _pairingCode, value); }

    private string _qrText = "";
    public string QrText { get => _qrText; set => SetProperty(ref _qrText, value); }

    public ObservableCollection<DiscoveredDevice> DiscoveredDevices { get; } = new();

    private DiscoveredDevice? _selectedDiscovered;
    public DiscoveredDevice? SelectedDiscovered
    {
        get => _selectedDiscovered;
        set
        {
            if (SetProperty(ref _selectedDiscovered, value) && value is not null)
            {
                Host = value.Address.ToString();
                Port = value.Port;
            }
        }
    }

    public ObservableCollection<UsbDevice> UsbDevices { get; } = new();

    private UsbDevice? _selectedUsbDevice;
    public UsbDevice? SelectedUsbDevice
    {
        get => _selectedUsbDevice;
        set => SetProperty(ref _selectedUsbDevice, value);
    }

    private string _appleServiceMessage = "Verificando o serviço USB da Apple…";
    public string AppleServiceMessage
    {
        get => _appleServiceMessage;
        private set => SetProperty(ref _appleServiceMessage, value);
    }

    private bool _appleServiceReady;
    public bool AppleBannerVisible => IsUsbTransport && !_appleServiceReady;

    private bool _isConnected;
    public bool IsConnected
    {
        get => _isConnected;
        private set
        {
            if (SetProperty(ref _isConnected, value))
            {
                RaisePropertyChanged(nameof(ConnectionStatus));
                ConnectCommand.RaiseCanExecuteChanged();
            }
        }
    }

    private bool _isConnecting;
    public bool IsConnecting
    {
        get => _isConnecting;
        private set
        {
            if (SetProperty(ref _isConnecting, value))
                RaisePropertyChanged(nameof(ConnectionStatus));
        }
    }

    private string _statusMessage = "Desconectado. Escolha Wi-Fi ou USB e conecte ao iPhone.";
    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string ConnectionStatus =>
        IsConnected ? $"Conectado ({(IsWifiTransport ? "Wi-Fi" : "USB")})"
        : IsConnecting ? "Conectando…"
        : "Desconectado";

    private string? _errorMessage;
    public string? ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
                RaisePropertyChanged(nameof(ErrorVisible));
        }
    }

    public bool ErrorVisible => !string.IsNullOrEmpty(ErrorMessage);

    private string? _ffmpegWarning;
    public string? FfmpegWarning
    {
        get => _ffmpegWarning;
        private set
        {
            if (SetProperty(ref _ffmpegWarning, value))
                RaisePropertyChanged(nameof(FfmpegWarningVisible));
        }
    }

    public bool FfmpegWarningVisible => !string.IsNullOrEmpty(FfmpegWarning);

    private string _virtualCameraStatus = "Câmera virtual: verificando…";
    public string VirtualCameraStatus
    {
        get => _virtualCameraStatus;
        private set => SetProperty(ref _virtualCameraStatus, value);
    }

    private bool _virtualCameraRegistered;
    public bool VirtualCameraRegistered
    {
        get => _virtualCameraRegistered;
        private set => SetProperty(ref _virtualCameraRegistered, value);
    }

    private bool _virtualCameraEnabled = true;
    /// <summary>Toggle: publicar o frame do iPhone na câmera virtual registrada.</summary>
    public bool VirtualCameraEnabled
    {
        get => _virtualCameraEnabled;
        set
        {
            if (SetProperty(ref _virtualCameraEnabled, value))
            {
                _settings.VirtualCameraEnabled = value;
                _settings.Save();
                UpdateNv12Publishing();
            }
        }
    }

    private void RefreshVirtualCameraStatus()
    {
        var status = VirtualCameraRegistration.GetStatus();
        VirtualCameraRegistered =
            status.State == VirtualCameraRegistrationState.Registered;
        VirtualCameraStatus =
            $"Câmera virtual: {status.Label}. {status.Detail}";
        UpdateNv12Publishing();
    }

    private void UpdateNv12Publishing() =>
        _decoder.PublishNv12 = _virtualCameraEnabled && _virtualCameraRegistered;

    private async Task RegisterVirtualCameraAsync()
    {
        _virtualCameraActionRunning = true;
        try
        {
            VirtualCameraStatus = "Câmera virtual: registrando " +
                "(confirme a janela de administrador do Windows)…";
            var result = await VirtualCameraRegistration.RegisterAsync(_log);
            RefreshVirtualCameraStatus();
            StatusMessage = result.Message;
            if (!result.Success)
                ShowError(result.Message);
        }
        finally
        {
            _virtualCameraActionRunning = false;
        }
    }

    private async Task UnregisterVirtualCameraAsync()
    {
        _virtualCameraActionRunning = true;
        try
        {
            VirtualCameraStatus = "Câmera virtual: desregistrando e limpando " +
                "(confirme a janela de administrador do Windows)…";
            var result = await VirtualCameraRegistration.UnregisterAsync(_log);
            RefreshVirtualCameraStatus();
            StatusMessage = result.Message;
            if (!result.Success)
                ShowError(result.Message);
        }
        finally
        {
            _virtualCameraActionRunning = false;
        }
    }

    private void OnNv12FrameDecoded(Nv12Frame frame)
    {
        // Publica o frame mais recente direto da thread do decoder, sem
        // fila: o barramento guarda um frame só e os consumidores leem no
        // ritmo deles. Preview/telemetria não passam por aqui.
        if (!_virtualCameraEnabled || !_virtualCameraRegistered)
            return;
        try
        {
            _framePublisher ??= new SharedFramePublisher(_log);
            _framePublisher.Publish(frame.Data, frame.Width, frame.Height,
                frame.Fps, frame.PtsMicroseconds);
        }
        catch (Exception ex)
        {
            if (!_publisherErrorLogged)
            {
                _publisherErrorLogged = true;
                _log.Error("Falha ao publicar frame na câmera virtual", ex);
            }
        }
    }

    // ---- Preview e telemetria ----
    private WriteableBitmap? _previewImage;
    public WriteableBitmap? PreviewImage
    {
        get => _previewImage;
        private set => SetProperty(ref _previewImage, value);
    }

    private string _telemetryResolution = "—";
    public string TelemetryResolution { get => _telemetryResolution; private set => SetProperty(ref _telemetryResolution, value); }

    private string _telemetryFps = "—";
    public string TelemetryFps { get => _telemetryFps; private set => SetProperty(ref _telemetryFps, value); }

    private string _telemetryBitrate = "—";
    public string TelemetryBitrate { get => _telemetryBitrate; private set => SetProperty(ref _telemetryBitrate, value); }

    private string _telemetryLatency = "—";
    public string TelemetryLatency { get => _telemetryLatency; private set => SetProperty(ref _telemetryLatency, value); }

    private string _telemetryDropped = "0";
    public string TelemetryDropped { get => _telemetryDropped; private set => SetProperty(ref _telemetryDropped, value); }

    private string _decoderPath = "—";
    public string DecoderPath { get => _decoderPath; private set => SetProperty(ref _decoderPath, value); }

    private bool _congestionVisible;
    public bool CongestionVisible
    {
        get => _congestionVisible;
        private set => SetProperty(ref _congestionVisible, value);
    }

    // ---- Controles sincronizados ----
    public ObservableCollection<LensCapability> Lenses { get; } = new();
    public ObservableCollection<ResolutionOption> Resolutions { get; } = new();
    public ObservableCollection<double> FpsOptions { get; } = new();
    public IReadOnlyList<string> CodecOptions { get; } = new[] { "h264", "hevc" };
    public IReadOnlyList<string> FocusModeOptions { get; } = new[] { "auto", "locked", "manual" };
    public IReadOnlyList<string> ExposureModeOptions { get; } = new[] { "auto", "locked", "custom" };
    public IReadOnlyList<string> WhiteBalanceModeOptions { get; } = new[] { "auto", "locked", "manual" };
    public ObservableCollection<string> StabilizationOptions { get; } = new() { "off", "standard", "cinematic" };
    public IReadOnlyList<int> RotationOptions { get; } = new[] { 0, 90, 180, 270 };

    private LensCapability? _selectedLens;
    public LensCapability? SelectedLens
    {
        get => _selectedLens;
        set
        {
            if (!SetProperty(ref _selectedLens, value) || value is null)
                return;
            RebuildFormatOptions(value);
            if (!_applyingRemote)
                QueuePatch(new CameraStatePatch { LensId = value.Id }, immediate: true);
        }
    }

    private ResolutionOption? _selectedResolution;
    public ResolutionOption? SelectedResolution
    {
        get => _selectedResolution;
        set
        {
            if (SetProperty(ref _selectedResolution, value) && value is not null && !_applyingRemote)
                PatchFormat(value.Width, value.Height, SelectedFps);
        }
    }

    private double _selectedFps = 30;
    public double SelectedFps
    {
        get => _selectedFps;
        set
        {
            if (SetProperty(ref _selectedFps, value) && !_applyingRemote && SelectedResolution is not null)
                PatchFormat(SelectedResolution.Width, SelectedResolution.Height, value);
        }
    }

    private string _selectedCodec = "h264";
    public string SelectedCodec
    {
        get => _selectedCodec;
        set
        {
            if (SetProperty(ref _selectedCodec, value) && !_applyingRemote)
                QueuePatch(new CameraStatePatch { Codec = value }, immediate: true);
        }
    }

    private double _bitrateMbps = 12;
    public double BitrateMbps
    {
        get => _bitrateMbps;
        set
        {
            if (SetProperty(ref _bitrateMbps, value) && !_applyingRemote)
                QueuePatch(new CameraStatePatch { BitrateBps = (int)(value * 1_000_000) });
        }
    }

    private double _zoom = 1;
    public double Zoom
    {
        get => _zoom;
        set
        {
            if (SetProperty(ref _zoom, value) && !_applyingRemote)
                QueuePatch(new CameraStatePatch { Zoom = value });
        }
    }

    private double _zoomMin = 1;
    public double ZoomMin { get => _zoomMin; private set => SetProperty(ref _zoomMin, value); }
    private double _zoomMax = 10;
    public double ZoomMax { get => _zoomMax; private set => SetProperty(ref _zoomMax, value); }

    private string _focusMode = "auto";
    public string FocusMode
    {
        get => _focusMode;
        set
        {
            if (SetProperty(ref _focusMode, value) && !_applyingRemote)
                QueuePatch(new CameraStatePatch { FocusMode = value }, immediate: true);
        }
    }

    private double _lensPosition = 0.5;
    public double LensPosition
    {
        get => _lensPosition;
        set
        {
            if (SetProperty(ref _lensPosition, value) && !_applyingRemote)
                QueuePatch(new CameraStatePatch { LensPosition = value, FocusMode = "manual" });
        }
    }

    private string _exposureMode = "auto";
    public string ExposureMode
    {
        get => _exposureMode;
        set
        {
            if (SetProperty(ref _exposureMode, value) && !_applyingRemote)
                QueuePatch(new CameraStatePatch { ExposureMode = value }, immediate: true);
        }
    }

    private double _iso = 100;
    public double Iso
    {
        get => _iso;
        set
        {
            if (SetProperty(ref _iso, value) && !_applyingRemote)
                QueuePatch(new CameraStatePatch { Iso = value, ExposureMode = "custom" });
        }
    }

    private double _isoMin = 25;
    public double IsoMin { get => _isoMin; private set => SetProperty(ref _isoMin, value); }
    private double _isoMax = 3200;
    public double IsoMax { get => _isoMax; private set => SetProperty(ref _isoMax, value); }

    private double _shutterSeconds = 1.0 / 120;
    public double ShutterSeconds
    {
        get => _shutterSeconds;
        set
        {
            if (SetProperty(ref _shutterSeconds, value) && !_applyingRemote)
                QueuePatch(new CameraStatePatch { ShutterSeconds = value, ExposureMode = "custom" });
            RaisePropertyChanged(nameof(ShutterLabel));
        }
    }

    public string ShutterLabel => _shutterSeconds > 0 ? $"1/{Math.Round(1 / _shutterSeconds):0}s" : "—";

    private double _shutterMin = 1.0 / 8000;
    public double ShutterMin { get => _shutterMin; private set => SetProperty(ref _shutterMin, value); }
    private double _shutterMax = 1;
    public double ShutterMax { get => _shutterMax; private set => SetProperty(ref _shutterMax, value); }

    private string _whiteBalanceMode = "auto";
    public string WhiteBalanceMode
    {
        get => _whiteBalanceMode;
        set
        {
            if (SetProperty(ref _whiteBalanceMode, value) && !_applyingRemote)
                QueuePatch(new CameraStatePatch { WhiteBalanceMode = value }, immediate: true);
        }
    }

    private double _whiteBalanceTemperature = 5200;
    public double WhiteBalanceTemperature
    {
        get => _whiteBalanceTemperature;
        set
        {
            if (SetProperty(ref _whiteBalanceTemperature, value) && !_applyingRemote)
                QueuePatch(new CameraStatePatch { WhiteBalanceTemperature = value, WhiteBalanceMode = "manual" });
        }
    }

    private double _whiteBalanceTint;
    public double WhiteBalanceTint
    {
        get => _whiteBalanceTint;
        set
        {
            if (SetProperty(ref _whiteBalanceTint, value) && !_applyingRemote)
                QueuePatch(new CameraStatePatch { WhiteBalanceTint = value, WhiteBalanceMode = "manual" });
        }
    }

    private string _stabilization = "standard";
    public string Stabilization
    {
        get => _stabilization;
        set
        {
            if (SetProperty(ref _stabilization, value) && !_applyingRemote)
                QueuePatch(new CameraStatePatch { Stabilization = value }, immediate: true);
        }
    }

    private bool _torchEnabled;
    public bool TorchEnabled
    {
        get => _torchEnabled;
        set
        {
            if (SetProperty(ref _torchEnabled, value) && !_applyingRemote)
                QueuePatch(new CameraStatePatch { TorchEnabled = value }, immediate: true);
        }
    }

    private double _torchLevel = 0.5;
    public double TorchLevel
    {
        get => _torchLevel;
        set
        {
            if (SetProperty(ref _torchLevel, value) && !_applyingRemote)
                QueuePatch(new CameraStatePatch { TorchLevel = value });
        }
    }

    private int _rotationDegrees;
    public int RotationDegrees
    {
        get => _rotationDegrees;
        set
        {
            if (SetProperty(ref _rotationDegrees, value) && !_applyingRemote)
                QueuePatch(new CameraStatePatch { RotationDegrees = value }, immediate: true);
        }
    }

    private bool _mirrored;
    public bool Mirrored
    {
        get => _mirrored;
        set
        {
            if (SetProperty(ref _mirrored, value) && !_applyingRemote)
                QueuePatch(new CameraStatePatch { Mirrored = value }, immediate: true);
        }
    }

    private bool _hdrEnabled;
    public bool HdrEnabled
    {
        get => _hdrEnabled;
        set
        {
            if (SetProperty(ref _hdrEnabled, value) && !_applyingRemote)
                QueuePatch(new CameraStatePatch { HdrEnabled = value, Codec = value ? "hevc" : SelectedCodec },
                    immediate: true);
        }
    }

    private bool _microphoneEnabled;
    public bool MicrophoneEnabled
    {
        get => _microphoneEnabled;
        set
        {
            if (SetProperty(ref _microphoneEnabled, value) && !_applyingRemote)
                QueuePatch(new CameraStatePatch { MicrophoneEnabled = value }, immediate: true);
            if (!value)
                _audio.Stop();
        }
    }

    // ---- Perfis e preferências ----
    public ObservableCollection<CameraProfile> Profiles { get; }

    private CameraProfile? _selectedProfile;
    public CameraProfile? SelectedProfile
    {
        get => _selectedProfile;
        set => SetProperty(ref _selectedProfile, value);
    }

    private string _newProfileName = "";
    public string NewProfileName { get => _newProfileName; set => SetProperty(ref _newProfileName, value); }

    private bool _startMinimized;
    public bool StartMinimized
    {
        get => _startMinimized;
        set
        {
            if (SetProperty(ref _startMinimized, value))
            {
                _settings.StartMinimizedToTray = value;
                _settings.Save();
            }
        }
    }

    private bool _autoReconnect = true;
    public bool AutoReconnect
    {
        get => _autoReconnect;
        set
        {
            if (SetProperty(ref _autoReconnect, value))
            {
                _settings.AutoReconnect = value;
                _settings.Save();
            }
        }
    }

    private double _audioVolume = 0.8;
    public double AudioVolume
    {
        get => _audioVolume;
        set
        {
            if (SetProperty(ref _audioVolume, value))
            {
                _audio.Volume = value;
                _settings.AudioVolume = value;
                _settings.Save();
            }
        }
    }

    private bool _audioMuted;
    public bool AudioMuted
    {
        get => _audioMuted;
        set
        {
            if (SetProperty(ref _audioMuted, value))
            {
                _audio.Muted = value;
                _settings.AudioMuted = value;
                _settings.Save();
            }
        }
    }

    // ---- Ações ----

    private void ApplyQrText()
    {
        if (TayCamConnectUri.TryParse(QrText, out var uri))
        {
            IsWifiTransport = true;
            Host = uri.Host;
            Port = uri.Port;
            PairingCode = uri.Code;
            StatusMessage = "Dados do QR aplicados. Clique em Conectar.";
        }
        else
        {
            ShowError("Texto do QR não reconhecido. Esperado: taycam://connect?host=…&port=27016&code=…");
        }
    }

    private async Task DiscoverAsync()
    {
        StatusMessage = "Procurando iPhones com TayCam na rede local…";
        try
        {
            var devices = await MdnsDiscovery.DiscoverAsync(TimeSpan.FromSeconds(3));
            DiscoveredDevices.Clear();
            foreach (var device in devices)
                DiscoveredDevices.Add(device);
            if (devices.Count > 0)
            {
                SelectedDiscovered = devices[0];
                StatusMessage = $"{devices.Count} aparelho(s) encontrado(s). Digite o código da tela do iPhone e conecte.";
            }
            else
            {
                StatusMessage = "Nenhum TayCam encontrado via mDNS. Confira o Wi-Fi, a permissão de rede local " +
                                "no iPhone, ou use IP manual / QR Code.";
            }
        }
        catch (Exception ex)
        {
            _log.Error("Descoberta mDNS falhou", ex);
            ShowError($"Descoberta mDNS falhou: {ex.Message}. Use IP manual ou QR Code.");
        }
    }

    private async Task CheckAppleServiceAsync()
    {
        try
        {
            var report = await AppleServiceChecker.CheckAsync();
            _appleServiceReady = report.IsReady;
            AppleServiceMessage = report.Message;
            RaisePropertyChanged(nameof(AppleBannerVisible));
            if (report.IsReady)
                await RefreshUsbDevicesAsync();
        }
        catch (Exception ex)
        {
            _log.Error("Verificação do serviço Apple falhou", ex);
            _appleServiceReady = false;
            AppleServiceMessage = $"Não foi possível verificar o serviço USB da Apple: {ex.Message}";
            RaisePropertyChanged(nameof(AppleBannerVisible));
        }
    }

    private async Task RefreshUsbDevicesAsync()
    {
        try
        {
            var devices = await UsbmuxdClient.ListDevicesAsync(TimeSpan.FromSeconds(1.5));
            UsbDevices.Clear();
            foreach (var device in devices)
                UsbDevices.Add(device);
            SelectedUsbDevice = UsbDevices.FirstOrDefault();
            if (IsUsbTransport)
                StatusMessage = devices.Count > 0
                    ? $"{devices.Count} iPhone(s) no USB. Digite o código da tela e conecte."
                    : "Serviço da Apple ativo, mas nenhum iPhone no cabo. Conecte o cabo, desbloqueie e confie neste computador.";
        }
        catch (Exception ex)
        {
            _log.Warn($"Listar aparelhos USB falhou: {ex.Message}");
        }
    }

    private async Task ConnectAsync()
    {
        if (IsConnected || IsConnecting)
            return;
        if (PairingCode.Trim().Length != 6 || !PairingCode.Trim().All(char.IsDigit))
        {
            ShowError("Digite o código de pareamento de 6 dígitos exibido no iPhone (ou cole o conteúdo do QR).");
            return;
        }

        _userDisconnected = false;
        _reconnectCts?.Cancel();
        IsConnecting = true;
        ErrorMessage = null;
        try
        {
            TcpClient tcp;
            string transport;
            if (IsWifiTransport)
            {
                if (string.IsNullOrWhiteSpace(Host))
                {
                    ShowError("Informe o IP do iPhone, use a descoberta mDNS ou cole o conteúdo do QR.");
                    return;
                }
                transport = "wifi";
                StatusMessage = $"Conectando em {Host}:{Port}…";
                tcp = new TcpClient { NoDelay = true };
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await tcp.ConnectAsync(Host.Trim(), Port, timeout.Token);
            }
            else
            {
                transport = "usb";
                var report = await AppleServiceChecker.CheckAsync();
                _appleServiceReady = report.IsReady;
                AppleServiceMessage = report.Message;
                RaisePropertyChanged(nameof(AppleBannerVisible));
                if (!report.IsReady)
                {
                    ShowError(report.Message);
                    return;
                }
                if (SelectedUsbDevice is null)
                    await RefreshUsbDevicesAsync();
                if (SelectedUsbDevice is null)
                {
                    ShowError("Nenhum iPhone detectado no USB. Conecte o cabo, desbloqueie o aparelho, " +
                              "toque em Confiar neste computador e verifique novamente.");
                    return;
                }
                StatusMessage = $"Conectando via USB em {SelectedUsbDevice}…";
                tcp = await UsbmuxdClient.ConnectToDeviceAsync(
                    SelectedUsbDevice.DeviceId, TayCamConstants.IPhoneTcpPort);
            }

            var session = new TayCamSession(tcp.GetStream(), tcp);
            SubscribeSession(session);
            _session = session;
            var hello = await session.ConnectAsync(transport, PairingCode.Trim(), TimeSpan.FromSeconds(8));
            _capabilities = hello.Capabilities;
            IsConnected = true;
            StatusMessage = $"Conectado a {hello.Device.Name} ({hello.Device.Model}, iOS {hello.Device.SystemVersion}).";
            _log.Info(StatusMessage);
            _settings.LastTransport = transport;
            _settings.LastHost = Host;
            _settings.Save();
            await session.RequestKeyframeAsync();

            if (_pendingProfile is not null)
            {
                var profile = _pendingProfile;
                _pendingProfile = null;
                ApplyProfile(profile);
            }
        }
        catch (Exception ex)
        {
            _log.Error("Conexão falhou", ex);
            ShowError(ex.Message);
            StatusMessage = "Não conectou. Confira o aviso acima e tente de novo.";
            if (_session is not null)
            {
                await _session.DisposeAsync();
                _session = null;
            }
        }
        finally
        {
            IsConnecting = false;
        }
    }

    private void SubscribeSession(TayCamSession session)
    {
        session.StateReceived += state =>
            System.Windows.Application.Current?.Dispatcher.Invoke(() => ApplyState(state));
        session.AckReceived += ack =>
            _log.Info($"ACK {ack.CommandId} revisão {ack.Revision} aceito={ack.Accepted}");
        session.ErrorReceived += error =>
            System.Windows.Application.Current?.Dispatcher.Invoke(() =>
                ShowError($"iPhone respondeu erro ({error.Code}): {error.Message}"));
        session.VideoConfigReceived += config =>
        {
            _log.Info($"VIDEO_CONFIG {config.Codec} {config.Width}x{config.Height}@{config.Fps}");
            if (_decoder.IsFfmpegAvailable)
                _decoder.Configure(config);
            System.Windows.Application.Current?.Dispatcher.Invoke(() =>
                TelemetryResolution = $"{config.Width}×{config.Height}");
        };
        session.VideoFrameReceived += frame =>
        {
            if (_decoder.IsFfmpegAvailable)
                _decoder.Enqueue(frame);
        };
        session.AudioConfigReceived += config => _audio.Configure(config);
        session.AudioFrameReceived += frame =>
        {
            if (_state?.MicrophoneEnabled == true)
                _audio.Enqueue(frame.Payload);
        };
        session.Disconnected += reason =>
            System.Windows.Application.Current?.Dispatcher.Invoke(() => OnDisconnected(session, reason));
    }

    private void OnDisconnected(TayCamSession session, string? reason)
    {
        if (!ReferenceEquals(_session, session))
            return;
        var wasConnected = IsConnected;
        IsConnected = false;
        _session = null;
        _audio.Stop();
        if (_userDisconnected)
        {
            StatusMessage = "Desconectado.";
            return;
        }
        if (wasConnected)
        {
            StatusMessage = $"Conexão caiu{(reason is null ? "" : $": {reason}")}";
            _log.Warn(StatusMessage);
            if (AutoReconnect)
                _ = ReconnectLoopAsync();
        }
    }

    private async Task ReconnectLoopAsync()
    {
        _reconnectCts?.Cancel();
        _reconnectCts = new CancellationTokenSource();
        var token = _reconnectCts.Token;
        var delay = TimeSpan.FromSeconds(2);
        try
        {
            while (!token.IsCancellationRequested && !_userDisconnected)
            {
                StatusMessage = $"Reconectando em {delay.TotalSeconds:0}s… (desmarque reconexão automática para parar)";
                await Task.Delay(delay, token);
                await ConnectAsync();
                if (IsConnected)
                    return;
                delay = TimeSpan.FromSeconds(Math.Min(15, delay.TotalSeconds * 2));
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task DisconnectAsync()
    {
        _userDisconnected = true;
        _reconnectCts?.Cancel();
        if (_session is not null)
        {
            await _session.SendByeAsync("windows fechou a conexão");
            await _session.DisposeAsync();
            _session = null;
        }
        IsConnected = false;
        _audio.Stop();
        StatusMessage = "Desconectado.";
    }

    // ---- Estado remoto → UI (sem eco) ----

    private void ApplyState(CameraState state)
    {
        _state = state;
        _applyingRemote = true;
        try
        {
            if (_capabilities is not null && Lenses.Count == 0)
            {
                foreach (var capabilityLens in _capabilities.Lenses)
                    Lenses.Add(capabilityLens);
            }
            var lens = Lenses.FirstOrDefault(l => l.Id == state.LensId) ?? SelectedLens;
            if (lens is not null && !ReferenceEquals(lens, SelectedLens))
                SelectedLens = lens;
            if (lens is not null)
            {
                ZoomMin = lens.MinZoom;
                ZoomMax = Math.Max(lens.MinZoom, lens.MaxZoom);
                IsoMin = lens.MinIso;
                IsoMax = Math.Max(lens.MinIso, lens.MaxIso);
                ShutterMin = Math.Max(1.0 / 8000, lens.MinExposureSeconds);
                ShutterMax = Math.Max(ShutterMin, lens.MaxExposureSeconds);
                StabilizationOptions.Clear();
                foreach (var mode in lens.StabilizationModes.DefaultIfEmpty("off"))
                    StabilizationOptions.Add(mode);
            }

            SelectedResolution = Resolutions.FirstOrDefault(
                r => r.Width == state.Width && r.Height == state.Height) ?? SelectedResolution;
            SelectedFps = state.Fps;
            SelectedCodec = state.Codec;
            BitrateMbps = state.BitrateBps / 1_000_000.0;
            Zoom = state.Zoom;
            FocusMode = state.FocusMode;
            LensPosition = state.LensPosition;
            ExposureMode = state.ExposureMode;
            Iso = state.Iso;
            ShutterSeconds = state.ShutterSeconds;
            WhiteBalanceMode = state.WhiteBalanceMode;
            WhiteBalanceTemperature = state.WhiteBalanceTemperature;
            WhiteBalanceTint = state.WhiteBalanceTint;
            Stabilization = state.Stabilization;
            TorchEnabled = state.TorchEnabled;
            TorchLevel = state.TorchLevel;
            RotationDegrees = state.RotationDegrees;
            Mirrored = state.Mirrored;
            HdrEnabled = state.HdrEnabled;
            MicrophoneEnabled = state.MicrophoneEnabled;
            TelemetryResolution = $"{state.Width}×{state.Height}";
        }
        finally
        {
            _applyingRemote = false;
        }
    }

    private void RebuildFormatOptions(LensCapability lens)
    {
        var currentResolution = SelectedResolution;
        Resolutions.Clear();
        foreach (var option in lens.Formats
                     .Select(f => new ResolutionOption(f.Width, f.Height))
                     .Distinct()
                     .OrderByDescending(r => (long)r.Width * r.Height))
            Resolutions.Add(option);
        FpsOptions.Clear();
        foreach (var fps in lens.Formats.Select(f => f.MaxFps).Distinct().OrderBy(f => f))
            FpsOptions.Add(fps);
        if (currentResolution is not null)
            SelectedResolution = Resolutions.FirstOrDefault(r => r == currentResolution);
    }

    private void PatchFormat(int width, int height, double fps)
    {
        if (SelectedLens is null)
            return;
        var format = FormatSelector.Closest(SelectedLens, width, height, fps, HdrEnabled);
        if (format is null)
            return;
        QueuePatch(new CameraStatePatch
        {
            FormatId = format.Id,
            Fps = Math.Clamp(fps, Math.Max(1, format.MinFps), format.MaxFps),
        }, immediate: true);
    }

    private void QueuePatch(CameraStatePatch patch, bool immediate = false)
    {
        if (_session is null || !IsConnected)
            return;
        _pendingPatch ??= new CameraStatePatch();
        _pendingPatch.MergeFrom(patch);
        if (immediate)
            _ = FlushPendingPatchAsync();
        else if (!_patchTimer.IsEnabled)
            _patchTimer.Start(); // sliders: no máximo ~10 comandos/s
    }

    private async Task FlushPendingPatchAsync()
    {
        var patch = _pendingPatch;
        _pendingPatch = null;
        if (patch is null || _session is null)
            return;
        try
        {
            await _session.SendCommandAsync(patch);
        }
        catch (Exception ex)
        {
            _log.Error("Enviar COMMAND falhou", ex);
            ShowError($"Falha ao enviar ajuste ao iPhone: {ex.Message}");
        }
    }

    // ---- Perfis ----

    private void ApplySelectedProfile()
    {
        if (SelectedProfile is null)
            return;
        IsWifiTransport = SelectedProfile.Transport != "usb";
        if (!IsConnected)
        {
            _pendingProfile = SelectedProfile;
            StatusMessage = $"Perfil \"{SelectedProfile.Name}\" será aplicado ao conectar.";
            return;
        }
        ApplyProfile(SelectedProfile);
    }

    private void ApplyProfile(CameraProfile profile)
    {
        if (SelectedLens is null)
            return;
        QueuePatch(FormatSelector.PatchForProfile(profile, SelectedLens), immediate: true);
        StatusMessage = $"Perfil \"{profile.Name}\" aplicado (limitado ao que o iPhone suporta).";
    }

    private void SaveCurrentAsProfile()
    {
        var name = NewProfileName.Trim();
        if (name.Length == 0)
        {
            ShowError("Digite um nome para o perfil antes de salvar.");
            return;
        }
        var profile = new CameraProfile
        {
            Name = name,
            Transport = IsWifiTransport ? "wifi" : "usb",
            TargetWidth = _state?.Width ?? SelectedResolution?.Width ?? 1920,
            TargetHeight = _state?.Height ?? SelectedResolution?.Height ?? 1080,
            TargetFps = _state?.Fps ?? SelectedFps,
            Codec = SelectedCodec,
            BitrateBps = (int)(BitrateMbps * 1_000_000),
            HdrEnabled = HdrEnabled,
            MicrophoneEnabled = MicrophoneEnabled,
        };
        Profiles.Add(profile);
        SelectedProfile = profile;
        NewProfileName = "";
        _profileStore.Save(Profiles.ToList());
        StatusMessage = $"Perfil \"{name}\" salvo.";
    }

    private void DeleteSelectedProfile()
    {
        if (SelectedProfile is null)
            return;
        Profiles.Remove(SelectedProfile);
        SelectedProfile = Profiles.FirstOrDefault();
        _profileStore.Save(Profiles.ToList());
    }

    // ---- Preview/telemetria ----

    private void OnFrameDecoded(DecodedFrame frame)
    {
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (PreviewImage is null
                || PreviewImage.PixelWidth != frame.Width
                || PreviewImage.PixelHeight != frame.Height)
            {
                PreviewImage = new WriteableBitmap(
                    frame.Width, frame.Height, 96, 96, PixelFormats.Bgra32, null);
            }
            PreviewImage.WritePixels(
                new Int32Rect(0, 0, frame.Width, frame.Height),
                frame.Bgra, frame.Width * 4, 0);
        }, DispatcherPriority.Render);
    }

    private void UpdateTelemetry()
    {
        if (++_telemetryTicks % 10 == 0 && !_virtualCameraActionRunning)
            RefreshVirtualCameraStatus();
        if (_session is null || !IsConnected)
            return;
        var stats = _session.Stats;
        TelemetryFps = $"{stats.ReceivedFps:0} fps";
        TelemetryBitrate = $"{stats.ReceivedBitrateBps / 1_000_000:0.0} Mbps";
        TelemetryLatency = stats.RoundTripMilliseconds is { } rtt
            ? $"~{rtt / 2:0} ms (RTT {rtt:0} ms)"
            : "—";
        var droppedTotal = (long)(_state?.DroppedFrames ?? 0) + _decoder.DroppedFrames;
        TelemetryDropped = droppedTotal.ToString();
        if (droppedTotal > _lastDroppedTotal && _lastDroppedTotal > 0)
        {
            _lastCongestionAt = DateTime.Now;
            CongestionVisible = true;
        }
        else if (CongestionVisible && DateTime.Now - _lastCongestionAt > TimeSpan.FromSeconds(10))
        {
            CongestionVisible = false;
        }
        _lastDroppedTotal = droppedTotal;
    }

    private void ShowError(string message)
    {
        ErrorMessage = message;
        _log.Warn(message);
    }

    public void Dispose()
    {
        _telemetryTimer.Stop();
        _patchTimer.Stop();
        _reconnectCts?.Cancel();
        if (_session is not null)
        {
            _ = _session.SendByeAsync("windows fechou");
            _ = _session.DisposeAsync();
        }
        _audio.Dispose();
        _decoder.Dispose();
        _framePublisher?.Dispose();
    }
}
