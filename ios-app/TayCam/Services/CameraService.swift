import AVFoundation
import CoreMedia
import Foundation

/// Sessão de captura: preview + sample buffers para o encoder + controles
/// nativos (foco, exposição, balanço de branco, zoom, torch, estabilização).
final class CameraService: NSObject, AVCaptureVideoDataOutputSampleBufferDelegate {
    let session = AVCaptureSession()
    private let sessionQueue = DispatchQueue(label: "com.tayrone.taycam.camera")
    private let outputQueue = DispatchQueue(label: "com.tayrone.taycam.video-output",
                                            qos: .userInteractive)
    private var videoOutput: AVCaptureVideoDataOutput?
    private(set) var currentDevice: AVCaptureDevice?
    private(set) var currentFormatId: String = ""

    /// Chamado na fila de saída para cada frame capturado.
    var onSampleBuffer: ((CMSampleBuffer) -> Void)?

    enum CameraError: Error, LocalizedError {
        case deviceUnavailable
        case cannotAddInput
        case cannotAddOutput
        case configurationFailed(String)

        var errorDescription: String? {
            switch self {
            case .deviceUnavailable: return "Câmera selecionada não está disponível."
            case .cannotAddInput: return "Não foi possível adicionar a câmera à sessão."
            case .cannotAddOutput: return "Não foi possível adicionar a saída de vídeo."
            case .configurationFailed(let detail): return "Falha ao configurar a câmera: \(detail)"
            }
        }
    }

    /// Configura (ou reconfigura) lente + formato + FPS. Bloqueante na fila
    /// da sessão; chame fora da main thread ou aceite a espera curta.
    func configure(device: AVCaptureDevice, format: AVCaptureDevice.Format,
                   formatId: String, fps: Double, hdrEnabled: Bool) throws {
        var thrown: Error?
        sessionQueue.sync {
            do {
                try self.configureLocked(device: device, format: format,
                                         formatId: formatId, fps: fps, hdrEnabled: hdrEnabled)
            } catch {
                thrown = error
            }
        }
        if let thrown { throw thrown }
    }

    private func configureLocked(device: AVCaptureDevice, format: AVCaptureDevice.Format,
                                 formatId: String, fps: Double, hdrEnabled: Bool) throws {
        // Valida tudo ANTES de tocar na sessão: valores inválidos aqui
        // levantam NSException no AVFoundation (não capturável em Swift)
        // e derrubam o app. Erro vira mensagem na tela, app continua aberto.
        guard device.formats.contains(format) else {
            throw CameraError.configurationFailed("Formato não pertence à câmera selecionada.")
        }
        let safeFps = fps.isFinite && fps > 0 ? fps : 30
        let clampedFps = Self.clampFps(safeFps, for: format)
        guard clampedFps.isFinite, clampedFps > 0 else {
            throw CameraError.configurationFailed("FPS inválido para o formato selecionado.")
        }
        let duration = CMTime(seconds: 1.0 / clampedFps, preferredTimescale: 600)
        guard duration.isValid, duration.value > 0 else {
            throw CameraError.configurationFailed("Duração de quadro inválida.")
        }

        session.beginConfiguration()
        session.sessionPreset = .inputPriority

        for input in session.inputs { session.removeInput(input) }
        let input: AVCaptureDeviceInput
        do {
            input = try AVCaptureDeviceInput(device: device)
        } catch {
            session.commitConfiguration()
            throw error
        }
        guard session.canAddInput(input) else {
            session.commitConfiguration()
            throw CameraError.cannotAddInput
        }
        session.addInput(input)

        if videoOutput == nil {
            let output = AVCaptureVideoDataOutput()
            output.alwaysDiscardsLateVideoFrames = true
            // Só pede 420f se a saída realmente suportar neste aparelho;
            // senão 420v; senão deixa o padrão do sistema.
            let available = output.availableVideoPixelFormatTypes
            if available.contains(kCVPixelFormatType_420YpCbCr8BiPlanarFullRange) {
                output.videoSettings = [
                    kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_420YpCbCr8BiPlanarFullRange,
                ]
            } else if available.contains(kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange) {
                output.videoSettings = [
                    kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange,
                ]
            }
            output.setSampleBufferDelegate(self, queue: outputQueue)
            guard session.canAddOutput(output) else {
                session.commitConfiguration()
                throw CameraError.cannotAddOutput
            }
            session.addOutput(output)
            videoOutput = output
        }

        do {
            try device.lockForConfiguration()
        } catch {
            session.commitConfiguration()
            throw error
        }
        if device.activeFormat != format {
            device.activeFormat = format
        }
        // Só fixa a duração se ela estiver dentro de um range suportado
        // pelo formato ativo (fora disso o AVFoundation levanta exceção).
        let durationSupported = device.activeFormat.videoSupportedFrameRateRanges.contains {
            CMTimeCompare(duration, $0.minFrameDuration) >= 0
                && CMTimeCompare(duration, $0.maxFrameDuration) <= 0
        }
        if durationSupported {
            device.activeVideoMinFrameDuration = duration
            device.activeVideoMaxFrameDuration = duration
        }
        if device.activeFormat.isVideoHDRSupported {
            device.automaticallyAdjustsVideoHDREnabled = false
            device.isVideoHDREnabled = hdrEnabled
        }
        device.unlockForConfiguration()

        currentDevice = device
        currentFormatId = formatId
        // Commit ANTES de startRunning: iniciar a sessão dentro da
        // transação begin/commitConfiguration levanta NSException e era
        // a causa provável do fechamento logo após a permissão de câmera.
        session.commitConfiguration()
        if !session.isRunning { session.startRunning() }
    }

    static func clampFps(_ fps: Double, for format: AVCaptureDevice.Format) -> Double {
        let ranges = format.videoSupportedFrameRateRanges
        guard let maxFps = ranges.map(\.maxFrameRate).max(),
              let minFps = ranges.map(\.minFrameRate).min() else { return fps }
        return min(max(fps, minFps), maxFps)
    }

    func start() {
        sessionQueue.async { [weak self] in
            guard let self, !self.session.isRunning else { return }
            self.session.startRunning()
        }
    }

    func stop() {
        sessionQueue.async { [weak self] in
            guard let self, self.session.isRunning else { return }
            self.session.stopRunning()
        }
    }

    // MARK: - Controles contínuos (aplicados no device atual)

    /// Aplica zoom/foco/exposição/WB/torch/estabilização e devolve o estado
    /// com os valores reais clampados pelo hardware.
    func applyControls(_ state: CameraState) -> CameraState {
        guard let device = currentDevice else { return state }
        var next = state
        do {
            try device.lockForConfiguration()
            defer { device.unlockForConfiguration() }

            let minZoom = max(1.0, Double(device.minAvailableVideoZoomFactor))
            let maxZoom = max(minZoom, Double(device.maxAvailableVideoZoomFactor))
            let requestedZoom = state.zoom.isFinite ? state.zoom : 1.0
            next.zoom = min(max(requestedZoom, minZoom), maxZoom)
            if next.zoom.isFinite {
                device.videoZoomFactor = CGFloat(next.zoom)
            }

            switch state.focusMode {
            case .auto:
                if device.isFocusModeSupported(.continuousAutoFocus) {
                    device.focusMode = .continuousAutoFocus
                }
            case .locked:
                if device.isFocusModeSupported(.locked) { device.focusMode = .locked }
            case .manual:
                if device.isFocusModeSupported(.locked) {
                    next.lensPosition = min(max(state.lensPosition.isFinite ? state.lensPosition : 0.5, 0), 1)
                    device.setFocusModeLocked(lensPosition: Float(next.lensPosition),
                                              completionHandler: nil)
                }
            }

            switch state.exposureMode {
            case .auto:
                if device.isExposureModeSupported(.continuousAutoExposure) {
                    device.exposureMode = .continuousAutoExposure
                }
            case .locked:
                if device.isExposureModeSupported(.locked) { device.exposureMode = .locked }
            case .custom:
                if device.isExposureModeSupported(.custom) {
                    let format = device.activeFormat
                    let minISO = Double(format.minISO)
                    let maxISO = max(minISO, Double(format.maxISO))
                    next.iso = min(max(state.iso.isFinite ? state.iso : minISO, minISO), maxISO)
                    var minSeconds = CMTimeGetSeconds(format.minExposureDuration)
                    var maxSeconds = CMTimeGetSeconds(format.maxExposureDuration)
                    if !minSeconds.isFinite || minSeconds <= 0 { minSeconds = 1.0 / 8000.0 }
                    if !maxSeconds.isFinite || maxSeconds < minSeconds { maxSeconds = minSeconds }
                    next.shutterSeconds = min(max(state.shutterSeconds.isFinite ? state.shutterSeconds : minSeconds, minSeconds), maxSeconds)
                    device.setExposureModeCustom(
                        duration: CMTime(seconds: next.shutterSeconds, preferredTimescale: 1_000_000),
                        iso: Float(next.iso), completionHandler: nil)
                }
            }

            switch state.whiteBalanceMode {
            case .auto:
                if device.isWhiteBalanceModeSupported(.continuousAutoWhiteBalance) {
                    device.whiteBalanceMode = .continuousAutoWhiteBalance
                }
            case .locked:
                if device.isWhiteBalanceModeSupported(.locked) { device.whiteBalanceMode = .locked }
            case .manual:
                if device.isWhiteBalanceModeSupported(.locked) {
                    next.whiteBalanceTemperature = min(max(state.whiteBalanceTemperature.isFinite ? state.whiteBalanceTemperature : 5200, 2000), 10000)
                    next.whiteBalanceTint = min(max(state.whiteBalanceTint.isFinite ? state.whiteBalanceTint : 0, -150), 150)
                    let temperatureAndTint = AVCaptureDevice.WhiteBalanceTemperatureAndTintValues(
                        temperature: Float(next.whiteBalanceTemperature),
                        tint: Float(next.whiteBalanceTint))
                    let gains = device.deviceWhiteBalanceGains(for: temperatureAndTint)
                    let clamped = Self.clampGains(gains, maxGain: device.maxWhiteBalanceGain)
                    device.setWhiteBalanceModeLocked(with: clamped, completionHandler: nil)
                }
            }

            if device.hasTorch {
                if state.torchEnabled {
                    next.torchLevel = min(max(state.torchLevel.isFinite ? state.torchLevel : 0.5, 0.01), 1.0)
                    try device.setTorchModeOn(level: Float(next.torchLevel))
                } else {
                    device.torchMode = .off
                }
            } else {
                next.torchEnabled = false
            }
        } catch {
            // lockForConfiguration/setTorchModeOn falharam: mantém o estado
            // pedido; o próximo STATE completo continua coerente com a UI.
        }

        if let connection = videoOutput?.connection(with: .video),
           connection.isVideoStabilizationSupported {
            // Só pede modo que o formato ATIVO suporta; pedir modo não
            // suportado levanta NSException no AVFoundation.
            let format = device.activeFormat
            switch state.stabilization {
            case .off:
                connection.preferredVideoStabilizationMode = .off
            case .standard:
                connection.preferredVideoStabilizationMode =
                    format.isVideoStabilizationModeSupported(.standard) ? .standard : .off
            case .cinematic:
                if format.isVideoStabilizationModeSupported(.cinematic) {
                    connection.preferredVideoStabilizationMode = .cinematic
                } else if format.isVideoStabilizationModeSupported(.standard) {
                    connection.preferredVideoStabilizationMode = .standard
                } else {
                    connection.preferredVideoStabilizationMode = .off
                }
            }
        }
        return next
    }

    private static func clampGains(_ gains: AVCaptureDevice.WhiteBalanceGains,
                                   maxGain: Float) -> AVCaptureDevice.WhiteBalanceGains {
        let cap = maxGain.isFinite && maxGain >= 1.0 ? maxGain : 1.0
        func clamp(_ value: Float) -> Float {
            value.isFinite ? min(max(value, 1.0), cap) : 1.0
        }
        return AVCaptureDevice.WhiteBalanceGains(
            redGain: clamp(gains.redGain),
            greenGain: clamp(gains.greenGain),
            blueGain: clamp(gains.blueGain))
    }

    // MARK: - AVCaptureVideoDataOutputSampleBufferDelegate

    func captureOutput(_ output: AVCaptureOutput,
                       didOutput sampleBuffer: CMSampleBuffer,
                       from connection: AVCaptureConnection) {
        onSampleBuffer?(sampleBuffer)
    }
}
