import Foundation
import Network

/// Servidor TCP (NWListener) na porta 27016 com anúncio Bonjour
/// `_taycam._tcp`. Um cliente por vez; framing incremental conforme
/// protocol/PROTOCOL.md; fila de envio limitada com descarte de P-frames.
///
/// Robustez (v0.1.3): falha transitória do listener/Bonjour
/// (ex.: NWError -65569 DefunctConnection, a conexão mDNS morreu ainda
/// aguardando conexão) NÃO é terminal. O listener reinicia sozinho com
/// backoff curto; se o Bonjour falhar repetidamente, o servidor continua
/// como TCP puro na porta 27016 (IP manual + código funciona sem
/// descoberta) e tenta o Bonjour de novo quando o app volta ao primeiro
/// plano. Erro de uma conexão individual nunca derruba o servidor.
final class NetworkServer {
    enum Event {
        /// Listener de pé. `bonjourEnabled == false` = TCP puro (só IP+código).
        case listening(bonjourEnabled: Bool)
        /// Listener caiu e está reiniciando sozinho (sem alerta modal).
        case restarting(String)
        /// Listener aguardando rede (estado .waiting do Network framework).
        case waiting(String)
        case clientConnected
        case clientDisconnected(String)
        case frame(WireFrame)
    }

    var onEvent: ((Event) -> Void)?

    private var listener: NWListener?
    private var connection: NWConnection?
    private var receiveBuffer = Data()
    private let queue = DispatchQueue(label: "com.tayrone.taycam.network", qos: .userInteractive)
    private var sequence: UInt64 = 0
    private var pendingVideoFrames = 0
    private(set) var droppedFrames: UInt64 = 0
    private(set) var isClientConnected = false

    // Ciclo de vida do listener (todo o estado vive em `queue`).
    private var desiredRunning = false
    private var deviceName = "TayCam"
    private var bonjourEnabled = true
    private var listenerReady = false
    private var listenerStartedAt = Date.distantPast
    private var consecutiveFailures = 0
    private var restartWork: DispatchWorkItem?
    private var waitingWatchdog: DispatchWorkItem?

    /// Acima deste número de frames de vídeo aguardando envio, P-frames
    /// novos são descartados (e um IDR é forçado por quem chama).
    private let maxPendingVideoFrames = 4
    var onVideoFrameDropped: (() -> Void)?

    func start(deviceName: String) {
        queue.async { [weak self] in
            guard let self else { return }
            self.desiredRunning = true
            self.deviceName = deviceName
            self.bonjourEnabled = true
            self.consecutiveFailures = 0
            self.startListenerLocked()
        }
    }

    /// Chamado quando o app volta ao primeiro plano: garante o listener
    /// de pé (recria se morreu, tenta Bonjour de novo se estava em TCP
    /// puro e ninguém está conectado).
    func ensureRunning() {
        queue.async { [weak self] in
            guard let self, self.desiredRunning else { return }
            if self.listener == nil {
                if self.restartWork == nil {
                    Diagnostics.stage("listener ausente no retorno ao app, reiniciando")
                    self.startListenerLocked()
                }
                return
            }
            if self.listenerReady, !self.bonjourEnabled, self.connection == nil {
                Diagnostics.stage("tentando Bonjour de novo (estava em TCP puro)")
                self.bonjourEnabled = true
                self.consecutiveFailures = 0
                self.startListenerLocked()
                return
            }
            if !self.listenerReady,
               Date().timeIntervalSince(self.listenerStartedAt) > 3,
               self.restartWork == nil {
                Diagnostics.stage("listener não ficou pronto, reiniciando")
                self.startListenerLocked()
            }
        }
    }

    func stop() {
        queue.async { [weak self] in
            guard let self else { return }
            self.desiredRunning = false
            self.restartWork?.cancel()
            self.restartWork = nil
            self.waitingWatchdog?.cancel()
            self.waitingWatchdog = nil
            self.connection?.cancel()
            self.connection = nil
            self.teardownListenerLocked()
            self.isClientConnected = false
            self.receiveBuffer.removeAll()
            self.pendingVideoFrames = 0
        }
    }

    func disconnectClient(reason: String) {
        send(type: .bye, payload: JSONCoding.encode(ByeMessage(reason: reason)))
        // Pequena espera para ERROR/BYE saírem antes de fechar o socket.
        queue.asyncAfter(deadline: .now() + 0.25) { [weak self] in
            self?.closeConnection(reason: reason)
        }
    }

    // MARK: - Listener (sempre em `queue`)

    private func teardownListenerLocked() {
        waitingWatchdog?.cancel()
        waitingWatchdog = nil
        if let old = listener {
            old.stateUpdateHandler = nil
            old.newConnectionHandler = nil
            old.cancel()
        }
        listener = nil
        listenerReady = false
    }

    private func startListenerLocked() {
        restartWork?.cancel()
        restartWork = nil
        teardownListenerLocked()
        guard desiredRunning else { return }
        do {
            let parameters = NWParameters.tcp
            parameters.allowLocalEndpointReuse = true
            if let tcpOptions = parameters.defaultProtocolStack.transportProtocol
                as? NWProtocolTCP.Options {
                tcpOptions.noDelay = true
            }
            guard let port = NWEndpoint.Port(rawValue: TayCamConstants.tcpPort) else {
                Diagnostics.stage("porta \(TayCamConstants.tcpPort) inválida")
                scheduleRestartLocked(after: 2)
                return
            }
            let newListener = try NWListener(using: parameters, on: port)
            if bonjourEnabled {
                let txtRecord = NWTXTRecord(
                    ["version": String(TayCamConstants.protocolVersion),
                     "device": deviceName])
                // Nome Bonjour: sem pontos e no máximo 63 bytes UTF-8,
                // senão o anúncio falha em aparelhos com nome longo.
                var serviceName = deviceName.replacingOccurrences(of: ".", with: " ")
                    .trimmingCharacters(in: .whitespacesAndNewlines)
                if serviceName.isEmpty { serviceName = "TayCam" }
                while serviceName.utf8.count > 63 { serviceName.removeLast() }
                newListener.service = NWListener.Service(
                    name: serviceName, type: TayCamConstants.bonjourServiceType,
                    domain: nil, txtRecord: txtRecord)
            }
            newListener.newConnectionHandler = { [weak self] newConnection in
                self?.accept(newConnection)
            }
            newListener.stateUpdateHandler = { [weak self, weak newListener] state in
                guard let self, let newListener else { return }
                // Handlers do Network framework chegam na fila do listener,
                // mas confina tudo em `queue` mesmo assim e ignora eventos
                // de listener antigo já substituído.
                self.queue.async {
                    guard self.listener === newListener else { return }
                    self.handleListenerStateLocked(state)
                }
            }
            listener = newListener
            listenerReady = false
            listenerStartedAt = Date()
            Diagnostics.stage(bonjourEnabled
                ? "listener iniciando (Bonjour + TCP \(TayCamConstants.tcpPort))"
                : "listener iniciando (TCP puro \(TayCamConstants.tcpPort), sem Bonjour)")
            newListener.start(queue: queue)
        } catch {
            Diagnostics.stage("falha ao criar listener: \(error.localizedDescription)")
            onEvent?(.restarting("Servidor de rede reiniciando…"))
            scheduleRestartLocked(after: backoffLocked())
        }
    }

    private func handleListenerStateLocked(_ state: NWListener.State) {
        switch state {
        case .ready:
            listenerReady = true
            waitingWatchdog?.cancel()
            waitingWatchdog = nil
            consecutiveFailures = 0
            Diagnostics.stage(bonjourEnabled
                ? "listener pronto, aguardando conexão (Bonjour)"
                : "listener pronto, aguardando conexão por IP (sem Bonjour)")
            onEvent?(.listening(bonjourEnabled: bonjourEnabled))
        case .waiting(let error):
            // Sem rede/interface no momento: pode se recuperar sozinho.
            // Se ficar preso em .waiting, o watchdog recria o listener.
            Diagnostics.stage("listener aguardando rede: \(error.localizedDescription)")
            onEvent?(.waiting("Aguardando rede…"))
            waitingWatchdog?.cancel()
            let watchdog = DispatchWorkItem { [weak self] in
                guard let self, self.desiredRunning, !self.listenerReady else { return }
                Diagnostics.stage("listener preso aguardando rede, reiniciando")
                self.startListenerLocked()
            }
            waitingWatchdog = watchdog
            queue.asyncAfter(deadline: .now() + 5, execute: watchdog)
        case .failed(let error):
            // Ex.: -65569 DefunctConnection (mDNS morreu). Transitório:
            // reinicia sozinho, sem modal e sem matar preview/câmera.
            listenerReady = false
            teardownListenerLocked()
            consecutiveFailures += 1
            Diagnostics.stage(
                "listener falhou (\(error.localizedDescription)), reiniciando "
                + "(tentativa \(consecutiveFailures))")
            var delay = backoffLocked()
            if bonjourEnabled, consecutiveFailures >= 2 {
                // Bonjour falhando repetidamente: segue como TCP puro,
                // IP + código continua funcionando sem descoberta.
                bonjourEnabled = false
                consecutiveFailures = 0
                delay = 0.5
                Diagnostics.stage("Bonjour indisponível, seguindo só com TCP por IP")
            }
            onEvent?(.restarting("Servidor de rede reiniciando…"))
            scheduleRestartLocked(after: delay)
        case .cancelled:
            listenerReady = false
        default:
            break
        }
    }

    private func backoffLocked() -> TimeInterval {
        // 0.5s, 1s, 2s, 4s, teto 8s — volta rápido sem martelar o mDNS.
        min(0.5 * pow(2.0, Double(max(consecutiveFailures - 1, 0))), 8)
    }

    private func scheduleRestartLocked(after delay: TimeInterval) {
        guard desiredRunning else { return }
        restartWork?.cancel()
        let work = DispatchWorkItem { [weak self] in
            guard let self, self.desiredRunning else { return }
            self.restartWork = nil
            self.startListenerLocked()
        }
        restartWork = work
        queue.asyncAfter(deadline: .now() + delay, execute: work)
    }

    // MARK: - Envio

    func send(type: MessageType, flags: FrameFlags = [],
              ptsMicroseconds: Int64 = 0, payload: Data) {
        queue.async { [weak self] in
            guard let self, let connection = self.connection else { return }
            let isDroppableVideo = type == .videoFrame && !flags.contains(.keyframe)
            if isDroppableVideo, self.pendingVideoFrames >= self.maxPendingVideoFrames {
                self.droppedFrames += 1
                self.onVideoFrameDropped?()
                return
            }
            let frame = WireProtocol.encode(type: type, flags: flags,
                                            sequence: self.sequence,
                                            ptsMicroseconds: ptsMicroseconds,
                                            payload: payload)
            self.sequence += 1
            if type == .videoFrame { self.pendingVideoFrames += 1 }
            connection.send(content: frame, completion: .contentProcessed { [weak self] error in
                guard let self else { return }
                self.queue.async {
                    if type == .videoFrame, self.pendingVideoFrames > 0 {
                        self.pendingVideoFrames -= 1
                    }
                    if let error {
                        self.closeConnection(
                            reason: "Erro de envio: \(error.localizedDescription)",
                            ifMatches: connection)
                    }
                }
            })
        }
    }

    // MARK: - Conexão e recepção

    private func accept(_ newConnection: NWConnection) {
        queue.async { [weak self] in
            guard let self else { return }
            if self.connection != nil {
                // Um cliente por vez: recusa o segundo com ERROR busy.
                newConnection.start(queue: self.queue)
                let payload = JSONCoding.encode(ErrorMessage(
                    code: "busy",
                    message: "Já existe um computador conectado ao TayCam.",
                    commandId: nil))
                let frame = WireProtocol.encode(type: .error, sequence: 0, payload: payload)
                newConnection.send(content: frame, completion: .contentProcessed { _ in
                    newConnection.cancel()
                })
                return
            }
            self.connection = newConnection
            self.receiveBuffer.removeAll()
            self.sequence = 0
            self.droppedFrames = 0
            self.pendingVideoFrames = 0
            self.isClientConnected = true
            Diagnostics.stage("conexão TCP aceita, aguardando HELLO")
            newConnection.stateUpdateHandler = { [weak self, weak newConnection] state in
                guard let self, let newConnection else { return }
                switch state {
                case .failed(let error):
                    self.queue.async {
                        self.closeConnection(
                            reason: "Conexão falhou: \(error.localizedDescription)",
                            ifMatches: newConnection)
                    }
                case .cancelled:
                    self.queue.async {
                        self.closeConnection(reason: "Conexão encerrada.",
                                             ifMatches: newConnection)
                    }
                default:
                    break
                }
            }
            newConnection.start(queue: self.queue)
            self.onEvent?(.clientConnected)
            self.receiveLoop(on: newConnection)
        }
    }

    private func receiveLoop(on connection: NWConnection) {
        connection.receive(minimumIncompleteLength: 1, maximumLength: 256 * 1024) {
            [weak self] data, _, isComplete, error in
            guard let self else { return }
            self.queue.async {
                guard self.connection === connection else { return }
                if let data, !data.isEmpty {
                    self.receiveBuffer.append(data)
                    self.drainFrames()
                }
                if let error {
                    self.closeConnection(
                        reason: "Erro de recepção: \(error.localizedDescription)",
                        ifMatches: connection)
                    return
                }
                if isComplete {
                    self.closeConnection(reason: "O computador desconectou.",
                                         ifMatches: connection)
                    return
                }
                if self.connection === connection {
                    self.receiveLoop(on: connection)
                }
            }
        }
    }

    private func drainFrames() {
        // Buffer sem frame completo acima do teto = protocolo quebrado;
        // fecha em vez de acumular memória sem limite.
        if receiveBuffer.count > TayCamConstants.maxPayloadLength + WireProtocol.headerLength {
            closeConnection(reason: "Frame recebido acima do limite do protocolo.")
            return
        }
        do {
            while let frame = try WireProtocol.decode(from: &receiveBuffer) {
                onEvent?(.frame(frame))
            }
        } catch {
            closeConnection(reason: "Frame inválido recebido: \(error.localizedDescription)")
        }
    }

    /// Fecha só a conexão individual; o listener continua de pé aguardando
    /// a próxima. `ifMatches` evita uma conexão antiga fechar a nova.
    private func closeConnection(reason: String, ifMatches expected: NWConnection? = nil) {
        guard let current = connection else { return }
        if let expected, current !== expected { return }
        current.stateUpdateHandler = nil
        current.cancel()
        connection = nil
        isClientConnected = false
        receiveBuffer.removeAll()
        pendingVideoFrames = 0
        onEvent?(.clientDisconnected(reason))
    }
}
