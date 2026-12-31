import AVFoundation
import Foundation
import UIKit

/// Estado único do app. Alterações locais (tela do iPhone) e remotas
/// (COMMAND do Windows) passam pelo mesmo `apply(patch:)`, que clampa aos
/// valores reais do hardware e transmite o STATE completo — sem eco.
@MainActor
final class AppViewModel: ObservableObject {
    @Published private(set) var state = CameraState()
    @Published private(set) var capabilities = Capabilities(lenses: [])
    @Published private(set) var pairingCode = DeviceUtilities.makePairingCode()
    @Published private(set) var localIPAddress: String?
    @Published private(set) var connectionStatus = "Aguardando conexão"
    @Published private(set) var transport: String?
    @Published private(set) var isClientConnected = false
    @Published var errorMessage: String?
    @Published private(set) var measuredFps: Double = 0
    @Published private(set) var measuredBitrateMbps: Double = 0
    @Published private(set) var droppedFrames: UInt64 = 0
    @Published private(set) var batteryLevel: Float = -1
    @Published private(set) var thermalDescription = DeviceUtilities.thermalStateDescription
    @Published var blackScreenEnabled = false
    /// Diagnóstico: etapa em que a sessão anterior parou (se fechou sozinha)
    /// e log curto das etapas, visível na tela.
    @Published private(set) var previousStage: String?
    @Published private(set) var diagnosticLog: [String] = []

    let camera = CameraService()
    private let discovery = CapabilityDiscovery()
    private let encoder = VideoEncoder()
    private let audio = AudioService()
    private let server = NetworkServer()

    private var handshakeDone = false
    private var firstFrameLogged = false
    private var started = false
    private var metricsTimer: Timer?
    private var pendingPatch: CameraStatePatch?
    private var pendingPatchWork: DispatchWorkItem?
    private var handshakeTimeoutWork: DispatchWorkItem?

    // Snapshot lido pelas filas de captura/encoder/áudio sem tocar a main.
    private struct StreamSnapshot {
        var streaming = false
        var handshakeDone = false
        var microphoneEnabled = false
        var mirrored = false
        var rotationDegrees = 0
        var hdrEnabled = false
        var codec: VideoCodec = .h264
        var width = 1920
        var height = 1080
        var fps: Double = 30
        var bitrateBps = 12_000_000
        var formatId = ""
        var videoConfigPending = false
    }
    private let snapshotLock = NSLock()
    private var snapshot = StreamSnapshot()
    private var framesInInterval = 0
    private var bytesInInterval = 0

    var currentLens: LensCapability? {
        capabilities.lenses.first { $0.id == state.lensId } ?? capabilities.lenses.first
    }

    /// Resoluções derivadas dos formatos reais da lente atual.
    var resolutionOptions: [(width: Int, height: Int)] {
        guard let lens = currentLens else { return [] }
        var seen = Set<String>()
        var options: [(Int, Int)] = []
        for format in lens.formats {
            let key = "\(format.width)x\(format.height)"
            if seen.insert(key).inserted { options.append((format.width, format.height)) }
        }
        return options.sorted { $0.0 * $0.1 < $1.0 * $1.1 }
    }

    /// FPS derivadas dos formatos reais na resolução atual.
    var fpsOptions: [Double] {
        guard let lens = currentLens else { return [] }
        let candidates: [Double] = [24, 25, 30, 48, 50, 60, 120, 240]
        let maxAvailable = lens.formats
            .filter { $0.width == state.width && $0.height == state.height }
            .map(\.maxFps).max() ?? 0
        return candidates.filter { $0 <= maxAvailable + 0.5 }
    }

    var pairingURI: String {
        DeviceUtilities.pairingURI(host: localIPAddress ?? "0.0.0.0", code: pairingCode)
    }

    // MARK: - Ciclo de vida

    func start() {
        guard !started else { return }
        started = true
        // Só mostra como "antes de fechar" se a sessão anterior parou no
        // meio do handshake/streaming (fechamento limpo não é diagnóstico).
        if let previous = Diagnostics.previousStage,
           !previous.hasPrefix("desconectado"),
           previous != "app aberto",
           !previous.hasPrefix("câmera pronta") {
            previousStage = previous
        }
        Diagnostics.stage("app aberto")
        refreshDiagnostics()
        UIDevice.current.isBatteryMonitoringEnabled = true
        wireCallbacks()
        localIPAddress = DeviceUtilities.wifiIPAddress()
        server.start(deviceName: UIDevice.current.name)
        startMetricsTimer()
        requestCameraPermission { [weak self] granted in
            guard let self else { return }
            if granted {
                self.setupCamera()
                Diagnostics.stage("câmera pronta (\(self.state.width)x\(self.state.height) @ \(Int(self.state.fps)) fps)")
                self.refreshDiagnostics()
            } else {
                self.errorMessage = "Permissão de câmera negada. Ative em Ajustes > TayCam > Câmera."
            }
        }
    }

    /// App voltou ao primeiro plano: o listener pode ter morrido em
    /// background (DefunctConnection) e a sessão de câmera pode ter sido
    /// interrompida. Garante os dois de pé sem reabrir o app.
    func ensureRunning() {
        guard started else { start(); return }
        localIPAddress = DeviceUtilities.wifiIPAddress()
        server.ensureRunning()
        camera.start()
        refreshDiagnostics()
    }

    func stop() {
        metricsTimer?.invalidate()
        server.stop()
        audio.stop()
        encoder.stop()
        camera.stop()
        UIApplication.shared.isIdleTimerDisabled = false
        started = false
    }

    private func requestCameraPermission(completion: @escaping @MainActor (Bool) -> Void) {
        switch AVCaptureDevice.authorizationStatus(for: .video) {
        case .authorized:
            completion(true)
        case .notDetermined:
            AVCaptureDevice.requestAccess(for: .video) { granted in
                Task { @MainActor in completion(granted) }
            }
        default:
            completion(false)
        }
    }

    private func setupCamera() {
        capabilities = discovery.discover()
        guard let lens = capabilities.lenses.first(where: { $0.position == "back" && $0.kind == "wide" })
                ?? capabilities.lenses.first else {
            errorMessage = "Nenhuma câmera encontrada neste aparelho."
            return
        }
        var initial = state
        initial.lensId = lens.id
        // Padrão seguro: 1080p30 se existir; senão o maior formato até 1080p.
        let preferred = lens.formats
            .filter { $0.width == 1920 && $0.height == 1080 && $0.maxFps >= 30 }
            .sorted { $0.maxFps < $1.maxFps }.first
            ?? lens.formats.filter { $0.width * $0.height <= 1920 * 1080 }
                .sorted { $0.width * $0.height > $1.width * $1.height }.first
            ?? lens.formats.first
        if let preferred {
            initial.formatId = preferred.id
            initial.width = preferred.width
            initial.height = preferred.height
            initial.fps = min(30, preferred.maxFps)
        }
        state = initial
        if apply(patch: CameraStatePatch(), origin: "ios") {
            errorMessage = nil
            return
        }
        // Fallback defensivo: tenta outros formatos (do menor para o
        // maior) e outras lentes antes de desistir. O app fica aberto
        // com a mensagem de erro mesmo se nenhum formato funcionar.
        for candidateLens in capabilities.lenses {
            let candidates = candidateLens.formats
                .filter { $0.width * $0.height <= 1920 * 1080 }
                .sorted { $0.width * $0.height < $1.width * $1.height }
            for candidate in candidates where candidate.id != initial.formatId {
                var attempt = state
                attempt.lensId = candidateLens.id
                attempt.formatId = candidate.id
                attempt.width = candidate.width
                attempt.height = candidate.height
                attempt.fps = min(30, candidate.maxFps)
                state = attempt
                if apply(patch: CameraStatePatch(), origin: "ios") {
                    errorMessage = nil
                    return
                }
            }
        }
        errorMessage = "Não foi possível iniciar a câmera neste aparelho. "
            + "Feche outros apps que usam a câmera e reabra o TayCam."
    }

    // MARK: - Aplicação de estado (caminho único local/remoto)

    /// Aplica um patch, clampa ao hardware real, atualiza `state`,
    /// incrementa `revision` e (se houver cliente) transmite STATE completo.
    @discardableResult
    func apply(patch: CameraStatePatch, origin: String,
               commandId: String? = nil, broadcastState: Bool = true) -> Bool {
        var next = patch.applied(to: state)
        // Sanitiza valores que podem vir de COMMAND remoto: NaN/infinito
        // ou dimensões absurdas não podem derrubar o app (overflow, etc.).
        if !next.fps.isFinite || next.fps <= 0 { next.fps = 30 }
        // Nenhum Double não-finito pode chegar ao JSONEncoder (derruba a
        // codificação do STATE/HELLO_IOS) nem ao hardware.
        if !next.zoom.isFinite { next.zoom = 1 }
        if !next.lensPosition.isFinite { next.lensPosition = 0.5 }
        if !next.iso.isFinite { next.iso = 100 }
        if !next.shutterSeconds.isFinite || next.shutterSeconds <= 0 { next.shutterSeconds = 1.0 / 120.0 }
        if !next.whiteBalanceTemperature.isFinite { next.whiteBalanceTemperature = 5200 }
        if !next.whiteBalanceTint.isFinite { next.whiteBalanceTint = 0 }
        if !next.torchLevel.isFinite { next.torchLevel = 0.5 }
        next.width = min(max(next.width, 16), 7680)
        next.height = min(max(next.height, 16), 4320)
        next.bitrateBps = min(max(next.bitrateBps, TayCamConstants.minBitrateBps),
                              TayCamConstants.maxBitrateBps)
        next.rotationDegrees = [0, 90, 180, 270].min {
            abs($0 - next.rotationDegrees) < abs($1 - next.rotationDegrees)
        } ?? 0
        if next.hdrEnabled { next.codec = .hevc } // HDR exige HEVC Main10

        guard let resolved = resolveFormat(for: next) else {
            errorMessage = "Nenhum formato de câmera compatível com o pedido."
            return false
        }
        next.lensId = resolved.lens.id
        next.formatId = resolved.format.id
        next.width = resolved.format.width
        next.height = resolved.format.height
        next.fps = min(max(next.fps, resolved.format.minFps), resolved.format.maxFps)
        if next.hdrEnabled, !resolved.format.hdrSupported {
            next.hdrEnabled = false
        }
        if !resolved.lens.hasTorch { next.torchEnabled = false }
        if !resolved.lens.stabilizationModes.contains(next.stabilization.rawValue) {
            next.stabilization = resolved.lens.stabilizationModes.contains("standard")
                ? .standard : .off
        }

        let cameraChanged = next.lensId != state.lensId || next.formatId != state.formatId
            || next.fps != state.fps || next.hdrEnabled != state.hdrEnabled
            || camera.currentFormatId != next.formatId
        if cameraChanged, let entry = discovery.formatIndex[next.formatId] {
            do {
                try camera.configure(device: entry.device, format: entry.format,
                                     formatId: next.formatId, fps: next.fps,
                                     hdrEnabled: next.hdrEnabled)
            } catch {
                errorMessage = error.localizedDescription
                return false
            }
        }

        // Encoder só é criado com cliente pareado: na abertura o app só
        // precisa de preview + rede, e qualquer falha do VideoToolbox
        // não pode derrubar a inicialização.
        if handshakeDone {
        let encoderConfig = VideoEncoder.Configuration(
            codec: next.codec, width: next.width, height: next.height,
            fps: next.fps, bitrateBps: next.bitrateBps, hdrEnabled: next.hdrEnabled)
        if !encoder.configure(encoderConfig) {
            // Codec/HDR indisponível: volta para H.264 SDR e reflete no STATE.
            next.codec = .h264
            next.hdrEnabled = false
            let fallback = VideoEncoder.Configuration(
                codec: .h264, width: next.width, height: next.height,
                fps: next.fps, bitrateBps: next.bitrateBps, hdrEnabled: false)
            if !encoder.configure(fallback) {
                errorMessage = "Encoder de vídeo indisponível neste aparelho."
                return false
            }
        }
        }

        next = camera.applyControls(next)

        if next.microphoneEnabled,
           AVCaptureDevice.authorizationStatus(for: .audio) != .authorized {
            // COMMAND remoto não pode ligar o mic sem permissão do sistema.
            next.microphoneEnabled = false
            errorMessage = "Microfone sem permissão. Ligue o microfone uma vez na tela do iPhone para autorizar."
        }
        if next.microphoneEnabled, !audio.isRunning {
            audio.start()
            if !audio.isRunning { next.microphoneEnabled = false }
        } else if !next.microphoneEnabled, audio.isRunning {
            audio.stop()
        }

        next.revision = state.revision + 1
        next.droppedFrames = server.droppedFrames
        let videoConfigChanged = next.codec != state.codec || next.width != state.width
            || next.height != state.height || next.formatId != state.formatId
            || next.hdrEnabled != state.hdrEnabled || next.rotationDegrees != state.rotationDegrees
            || next.mirrored != state.mirrored
        state = next
        updateSnapshot(videoConfigPending: videoConfigChanged)
        UIApplication.shared.isIdleTimerDisabled = next.streaming
        encoder.requestKeyframe()

        if handshakeDone {
            if next.microphoneEnabled, let audioConfig = audio.configuration {
                server.send(type: .audioConfig, payload: JSONCoding.encode(AudioConfigMessage(
                    encoding: "pcm_s16le", sampleRate: audioConfig.sampleRate,
                    channels: audioConfig.channels, bitsPerSample: 16)))
            }
            if let commandId {
                server.send(type: .ack, payload: JSONCoding.encode(AckMessage(
                    commandId: commandId, revision: next.revision, accepted: true)))
            }
            if broadcastState {
                server.send(type: .state, payload: JSONCoding.encode(next))
            }
        }
        return true
    }

    /// Controles contínuos (sliders): atualiza a UI na hora e aplica/
    /// transmite no máximo a cada 100 ms, acumulando o patch.
    func applyContinuous(patch: CameraStatePatch) {
        state = patch.applied(to: state)
        if var pending = pendingPatch {
            pending = Self.merge(pending, patch)
            pendingPatch = pending
        } else {
            pendingPatch = patch
        }
        pendingPatchWork?.cancel()
        let work = DispatchWorkItem { [weak self] in
            Task { @MainActor in
                guard let self, let pending = self.pendingPatch else { return }
                self.pendingPatch = nil
                self.apply(patch: pending, origin: "ios")
            }
        }
        pendingPatchWork = work
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.1, execute: work)
    }

    private static func merge(_ base: CameraStatePatch,
                              _ overlay: CameraStatePatch) -> CameraStatePatch {
        var result = base
        if let v = overlay.streaming { result.streaming = v }
        if let v = overlay.lensId { result.lensId = v }
        if let v = overlay.formatId { result.formatId = v }
        if let v = overlay.width { result.width = v }
        if let v = overlay.height { result.height = v }
        if let v = overlay.fps { result.fps = v }
        if let v = overlay.codec { result.codec = v }
        if let v = overlay.bitrateBps { result.bitrateBps = v }
        if let v = overlay.zoom { result.zoom = v }
        if let v = overlay.focusMode { result.focusMode = v }
        if let v = overlay.lensPosition { result.lensPosition = v }
        if let v = overlay.exposureMode { result.exposureMode = v }
        if let v = overlay.iso { result.iso = v }
        if let v = overlay.shutterSeconds { result.shutterSeconds = v }
        if let v = overlay.whiteBalanceMode { result.whiteBalanceMode = v }
        if let v = overlay.whiteBalanceTemperature { result.whiteBalanceTemperature = v }
        if let v = overlay.whiteBalanceTint { result.whiteBalanceTint = v }
        if let v = overlay.stabilization { result.stabilization = v }
        if let v = overlay.torchEnabled { result.torchEnabled = v }
        if let v = overlay.torchLevel { result.torchLevel = v }
        if let v = overlay.rotationDegrees { result.rotationDegrees = v }
        if let v = overlay.mirrored { result.mirrored = v }
        if let v = overlay.hdrEnabled { result.hdrEnabled = v }
        if let v = overlay.microphoneEnabled { result.microphoneEnabled = v }
        return result
    }

    private func resolveFormat(for desired: CameraState)
        -> (lens: LensCapability, format: FormatCapability)? {
        let lens = capabilities.lenses.first { $0.id == desired.lensId }
            ?? capabilities.lenses.first
        guard let lens, !lens.formats.isEmpty else { return nil }
        // Formato exato pedido e coerente com resolução/FPS desejados.
        if let exact = lens.formats.first(where: { $0.id == desired.formatId }),
           exact.width == desired.width, exact.height == desired.height,
           exact.maxFps + 0.5 >= desired.fps {
            return (lens, exact)
        }
        var candidates = lens.formats.filter {
            $0.width == desired.width && $0.height == desired.height
        }
        if candidates.isEmpty {
            // Resolução inexistente nesta lente: usa a mais próxima em área.
            let targetArea = desired.width * desired.height
            guard let nearest = lens.formats.min(by: {
                abs($0.width * $0.height - targetArea) < abs($1.width * $1.height - targetArea)
            }) else { return nil }
            candidates = lens.formats.filter {
                $0.width == nearest.width && $0.height == nearest.height
            }
        }
        let fpsCapable = candidates.filter { $0.maxFps + 0.5 >= desired.fps }
        let pool = fpsCapable.isEmpty ? candidates : fpsCapable
        let best = pool.sorted { a, b in
            let aScore = (a.hdrSupported == desired.hdrEnabled ? 0 : 2)
                + (a.pixelFormat == "420f" ? 0 : 1)
            let bScore = (b.hdrSupported == desired.hdrEnabled ? 0 : 2)
                + (b.pixelFormat == "420f" ? 0 : 1)
            if aScore != bScore { return aScore < bScore }
            return a.maxFps < b.maxFps
        }.first
        guard let best else { return nil }
        return (lens, best)
    }

    func regeneratePairingCode() {
        pairingCode = DeviceUtilities.makePairingCode()
        if isClientConnected {
            server.disconnectClient(reason: "Código de pareamento regenerado.")
        }
    }

    func setMicrophoneEnabled(_ enabled: Bool) {
        guard enabled else {
            apply(patch: CameraStatePatch(microphoneEnabled: false), origin: "ios")
            return
        }
        switch AVCaptureDevice.authorizationStatus(for: .audio) {
        case .authorized:
            apply(patch: CameraStatePatch(microphoneEnabled: true), origin: "ios")
        case .notDetermined:
            AVCaptureDevice.requestAccess(for: .audio) { [weak self] granted in
                Task { @MainActor in
                    guard let self else { return }
                    if granted {
                        self.apply(patch: CameraStatePatch(microphoneEnabled: true), origin: "ios")
                    } else {
                        self.errorMessage = "Permissão de microfone negada."
                    }
                }
            }
        default:
            errorMessage = "Permissão de microfone negada. Ative em Ajustes > TayCam > Microfone."
        }
    }

    // MARK: - Callbacks dos serviços

    private func wireCallbacks() {
        camera.onSampleBuffer = { [weak self] sampleBuffer in
            guard let self else { return }
            self.snapshotLock.lock()
            let snap = self.snapshot
            self.snapshotLock.unlock()
            guard snap.streaming, snap.handshakeDone else { return }
            self.encoder.encode(sampleBuffer: sampleBuffer)
        }
        encoder.onEncodedFrame = { [weak self] frame in
            guard let self else { return }
            self.snapshotLock.lock()
            var snap = self.snapshot
            let sendConfig = snap.videoConfigPending && frame.isKeyframe
            if sendConfig {
                snap.videoConfigPending = false
                self.snapshot = snap
            }
            self.framesInInterval += 1
            self.bytesInInterval += frame.annexBData.count
            self.snapshotLock.unlock()
            guard snap.streaming, snap.handshakeDone else { return }
            self.snapshotLock.lock()
            let logFirstFrame = !self.firstFrameLogged
            self.firstFrameLogged = true
            self.snapshotLock.unlock()
            if logFirstFrame {
                Diagnostics.stage("primeiro frame codificado e enviado")
            }
            if sendConfig {
                let config = VideoConfigMessage(
                    codec: snap.codec, width: snap.width, height: snap.height,
                    fps: snap.fps, bitrateBps: snap.bitrateBps,
                    rotationDegrees: snap.rotationDegrees, mirrored: snap.mirrored,
                    hdrEnabled: snap.hdrEnabled, formatId: snap.formatId,
                    parameterSets: frame.parameterSets.map { $0.base64EncodedString() })
                self.server.send(type: .videoConfig, payload: JSONCoding.encode(config))
            }
            var flags: FrameFlags = .rotation(degrees: snap.rotationDegrees)
            if frame.isKeyframe { flags.insert(.keyframe) }
            if snap.mirrored { flags.insert(.mirrored) }
            if snap.hdrEnabled { flags.insert(.hdr) }
            self.server.send(type: .videoFrame, flags: flags,
                             ptsMicroseconds: frame.ptsMicroseconds,
                             payload: frame.annexBData)
        }
        // Erro de encode não é alerta modal: o encoder recria a sessão
        // sozinho; aqui só registra no diagnóstico visível na tela.
        encoder.onError = { message in
            Diagnostics.stage("encoder: \(message)")
        }
        encoder.onDiagnostic = { [weak self] message in
            Diagnostics.stage(message)
            Task { @MainActor in self?.refreshDiagnostics() }
        }
        encoder.onConfigurationChanged = { [weak self] config in
            Task { @MainActor in
                guard let self else { return }
                // Dimensão real do buffer vira a dimensão anunciada:
                // STATE e VIDEO_CONFIG refletem o que está sendo enviado.
                self.state.width = config.width
                self.state.height = config.height
                self.state.revision += 1
                self.updateSnapshot(videoConfigPending: true)
                if self.handshakeDone {
                    self.server.send(type: .state,
                                     payload: JSONCoding.encode(self.state))
                }
                self.refreshDiagnostics()
            }
        }
        audio.onAudioFrame = { [weak self] data, pts in
            guard let self else { return }
            self.snapshotLock.lock()
            let snap = self.snapshot
            self.snapshotLock.unlock()
            guard snap.streaming, snap.handshakeDone, snap.microphoneEnabled else { return }
            self.server.send(type: .audioFrame, ptsMicroseconds: pts, payload: data)
        }
        audio.onError = { [weak self] message in
            Task { @MainActor in self?.errorMessage = message }
        }
        server.onVideoFrameDropped = { [weak self] in
            // Congestionamento: descarta P-frames e força IDR ao drenar.
            self?.encoder.requestKeyframe()
        }
        server.onEvent = { [weak self] event in
            Task { @MainActor in self?.handleServerEvent(event) }
        }
    }

    private func updateSnapshot(videoConfigPending: Bool) {
        snapshotLock.lock()
        snapshot.streaming = state.streaming
        snapshot.handshakeDone = handshakeDone
        snapshot.microphoneEnabled = state.microphoneEnabled
        snapshot.mirrored = state.mirrored
        snapshot.rotationDegrees = state.rotationDegrees
        snapshot.hdrEnabled = state.hdrEnabled
        snapshot.codec = state.codec
        snapshot.width = state.width
        snapshot.height = state.height
        snapshot.fps = state.fps
        snapshot.bitrateBps = state.bitrateBps
        snapshot.formatId = state.formatId
        if videoConfigPending { snapshot.videoConfigPending = true }
        snapshotLock.unlock()
    }

    // MARK: - Rede / handshake

    private func handleServerEvent(_ event: NetworkServer.Event) {
        switch event {
        case .listening(let bonjourEnabled):
            connectionStatus = bonjourEnabled
                ? "Aguardando conexão (porta \(TayCamConstants.tcpPort))"
                : "Aguardando conexão por IP (porta \(TayCamConstants.tcpPort))"
            localIPAddress = DeviceUtilities.wifiIPAddress()
            refreshDiagnostics()
        case .restarting(let message):
            // Falha transitória do listener: sem alerta modal, o servidor
            // volta sozinho em segundos e o preview continua.
            if !isClientConnected { connectionStatus = message }
            refreshDiagnostics()
        case .waiting(let message):
            if !isClientConnected { connectionStatus = message }
            refreshDiagnostics()
        case .clientConnected:
            Diagnostics.stage("computador conectou, aguardando HELLO")
            refreshDiagnostics()
            isClientConnected = true
            handshakeDone = false
            snapshotLock.lock(); firstFrameLogged = false; snapshotLock.unlock()
            connectionStatus = "Computador conectado, aguardando pareamento…"
            let timeout = DispatchWorkItem { [weak self] in
                Task { @MainActor in
                    guard let self, self.isClientConnected, !self.handshakeDone else { return }
                    self.server.disconnectClient(reason: "Handshake não concluído a tempo.")
                }
            }
            handshakeTimeoutWork?.cancel()
            handshakeTimeoutWork = timeout
            DispatchQueue.main.asyncAfter(deadline: .now() + 5, execute: timeout)
        case .clientDisconnected(let reason):
            Diagnostics.stage("desconectado: \(reason)")
            refreshDiagnostics()
            isClientConnected = false
            handshakeDone = false
            transport = nil
            // Desconexão do PC não é erro: listener segue de pé aguardando
            // reconexão, sem alerta modal.
            connectionStatus = "Aguardando conexão (porta \(TayCamConstants.tcpPort))"
            localIPAddress = DeviceUtilities.wifiIPAddress()
            updateSnapshot(videoConfigPending: false)
        case .frame(let frame):
            handleFrame(frame)
        }
    }

    private func handleFrame(_ frame: WireFrame) {
        switch frame.type {
        case .helloWindows:
            guard let hello = JSONCoding.decode(HelloWindows.self, from: frame.payload) else {
                rejectClient(code: "internal", message: "HELLO_WINDOWS inválido.")
                return
            }
            guard hello.protocolVersion == TayCamConstants.protocolVersion else {
                rejectClient(code: "unsupported_value",
                             message: "Versão de protocolo \(hello.protocolVersion) não suportada.")
                return
            }
            guard hello.pairingCode == pairingCode else {
                rejectClient(code: "invalid_pairing_code",
                             message: "Código de pareamento incorreto.")
                return
            }
            handshakeTimeoutWork?.cancel()
            Diagnostics.stage("HELLO recebido, código aceito")
            handshakeDone = true
            transport = hello.transport
            connectionStatus = hello.transport == "usb"
                ? "Conectado via USB" : "Conectado via Wi-Fi"
            let reply = HelloIOS(protocolVersion: TayCamConstants.protocolVersion,
                                 appVersion: TayCamConstants.appVersion,
                                 device: DeviceUtilities.deviceInfo,
                                 capabilities: capabilities,
                                 state: state)
            server.send(type: .helloIOS, payload: JSONCoding.encode(reply))
            Diagnostics.stage("HELLO_IOS enviado")
            if state.microphoneEnabled, let audioConfig = audio.configuration {
                server.send(type: .audioConfig, payload: JSONCoding.encode(AudioConfigMessage(
                    encoding: "pcm_s16le", sampleRate: audioConfig.sampleRate,
                    channels: audioConfig.channels, bitsPerSample: 16)))
            }
            // Agora sim cria o encoder (adiado da inicialização). O snapshot
            // de streaming só é liberado DEPOIS do encoder existir, para
            // nenhum frame chegar a um encoder ainda não configurado.
            let encoderReady = apply(patch: CameraStatePatch(), origin: "ios",
                                     broadcastState: false)
            Diagnostics.stage(encoderReady
                ? "encoder criado, streaming liberado"
                : "encoder falhou (erro na tela)")
            refreshDiagnostics()
            updateSnapshot(videoConfigPending: true)
            encoder.requestKeyframe()
        case .command:
            guard handshakeDone else {
                rejectClient(code: "handshake_required",
                             message: "Envie HELLO_WINDOWS antes de comandos.")
                return
            }
            guard let command = JSONCoding.decode(CommandMessage.self, from: frame.payload) else {
                server.send(type: .error, payload: JSONCoding.encode(ErrorMessage(
                    code: "internal", message: "COMMAND inválido.", commandId: nil)))
                return
            }
            Diagnostics.stage("COMMAND recebido")
            let accepted = apply(patch: command.patch, origin: command.origin,
                                 commandId: command.commandId)
            Diagnostics.stage(accepted ? "COMMAND aplicado" : "COMMAND recusado")
            refreshDiagnostics()
            if !accepted {
                server.send(type: .ack, payload: JSONCoding.encode(AckMessage(
                    commandId: command.commandId, revision: state.revision, accepted: false)))
            }
        case .requestKeyframe:
            if handshakeDone { encoder.requestKeyframe() }
        case .ping:
            server.send(type: .pong, payload: frame.payload)
        case .bye:
            handshakeDone = false
            updateSnapshot(videoConfigPending: false)
            server.disconnectClient(reason: "Encerrado pelo computador.")
        default:
            break
        }
    }

    private func rejectClient(code: String, message: String) {
        server.send(type: .error, payload: JSONCoding.encode(ErrorMessage(
            code: code, message: message, commandId: nil)))
        handshakeDone = false
        updateSnapshot(videoConfigPending: false)
        server.disconnectClient(reason: message)
    }

    private func refreshDiagnostics() {
        diagnosticLog = Diagnostics.logLines
    }

    // MARK: - Métricas

    private func startMetricsTimer() {
        metricsTimer?.invalidate()
        metricsTimer = Timer.scheduledTimer(withTimeInterval: 1.0, repeats: true) { [weak self] _ in
            Task { @MainActor in
                guard let self else { return }
                self.snapshotLock.lock()
                let frames = self.framesInInterval
                let bytes = self.bytesInInterval
                self.framesInInterval = 0
                self.bytesInInterval = 0
                self.snapshotLock.unlock()
                self.measuredFps = Double(frames)
                self.measuredBitrateMbps = Double(bytes) * 8 / 1_000_000
                self.droppedFrames = self.server.droppedFrames
                self.batteryLevel = UIDevice.current.batteryLevel
                self.thermalDescription = DeviceUtilities.thermalStateDescription
                self.localIPAddress = DeviceUtilities.wifiIPAddress()
                self.refreshDiagnostics()
            }
        }
    }
}
