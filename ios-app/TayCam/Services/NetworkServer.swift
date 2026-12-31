import Foundation
import Network

/// Servidor TCP (NWListener) na porta 27016 com anúncio Bonjour
/// `_taycam._tcp`. Um cliente por vez; framing incremental conforme
/// protocol/PROTOCOL.md; fila de envio limitada com descarte de P-frames.
final class NetworkServer {
    enum Event {
        case listening
        case clientConnected
        case clientDisconnected(String)
        case frame(WireFrame)
        case failed(String)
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

    /// Acima deste número de frames de vídeo aguardando envio, P-frames
    /// novos são descartados (e um IDR é forçado por quem chama).
    private let maxPendingVideoFrames = 4
    var onVideoFrameDropped: (() -> Void)?

    func start(deviceName: String) {
        stop()
        do {
            let parameters = NWParameters.tcp
            parameters.allowLocalEndpointReuse = true
            if let tcpOptions = parameters.defaultProtocolStack.transportProtocol
                as? NWProtocolTCP.Options {
                tcpOptions.noDelay = true
            }
            guard let port = NWEndpoint.Port(rawValue: TayCamConstants.tcpPort) else {
                onEvent?(.failed("Porta \(TayCamConstants.tcpPort) inválida."))
                return
            }
            let listener = try NWListener(using: parameters, on: port)
            let txtRecord = NWTXTRecord(["version": String(TayCamConstants.protocolVersion),
                                         "device": deviceName])
            // Nome Bonjour: sem pontos e no máximo 63 bytes UTF-8, senão o
            // anúncio falha em aparelhos com nome longo/com caracteres raros.
            var serviceName = deviceName.replacingOccurrences(of: ".", with: " ")
                .trimmingCharacters(in: .whitespacesAndNewlines)
            if serviceName.isEmpty { serviceName = "TayCam" }
            while serviceName.utf8.count > 63 { serviceName.removeLast() }
            listener.service = NWListener.Service(
                name: serviceName, type: TayCamConstants.bonjourServiceType,
                domain: nil, txtRecord: txtRecord)
            listener.newConnectionHandler = { [weak self] newConnection in
                self?.accept(newConnection)
            }
            listener.stateUpdateHandler = { [weak self] state in
                switch state {
                case .ready:
                    self?.onEvent?(.listening)
                case .failed(let error):
                    self?.onEvent?(.failed("Servidor de rede falhou: \(error.localizedDescription)"))
                default:
                    break
                }
            }
            self.listener = listener
            listener.start(queue: queue)
        } catch {
            onEvent?(.failed("Não foi possível abrir a porta \(TayCamConstants.tcpPort): \(error.localizedDescription)"))
        }
    }

    func stop() {
        // Todo o estado vive na fila de rede; stop() pode vir da main.
        queue.async { [weak self] in
            guard let self else { return }
            self.connection?.cancel()
            self.connection = nil
            self.listener?.cancel()
            self.listener = nil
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
                        self.closeConnection(reason: "Erro de envio: \(error.localizedDescription)")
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
            newConnection.stateUpdateHandler = { [weak self] state in
                switch state {
                case .failed(let error):
                    self?.queue.async {
                        self?.closeConnection(reason: "Conexão falhou: \(error.localizedDescription)")
                    }
                case .cancelled:
                    self?.queue.async { self?.closeConnection(reason: "Conexão encerrada.") }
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
                if let data, !data.isEmpty {
                    self.receiveBuffer.append(data)
                    self.drainFrames()
                }
                if let error {
                    self.closeConnection(reason: "Erro de recepção: \(error.localizedDescription)")
                    return
                }
                if isComplete {
                    self.closeConnection(reason: "O computador desconectou.")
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

    private func closeConnection(reason: String) {
        guard connection != nil else { return }
        connection?.cancel()
        connection = nil
        isClientConnected = false
        receiveBuffer.removeAll()
        pendingVideoFrames = 0
        onEvent?(.clientDisconnected(reason))
    }
}
