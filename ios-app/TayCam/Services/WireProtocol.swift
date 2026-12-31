import Foundation

/// Frame binário do protocolo TayCam v1: header fixo de 32 bytes big-endian.
/// Layout (offsets): magic 0..<4 "TCAM", version 4, type 5, flags 6..<8,
/// headerLength 8..<10 (=32), reserved 10..<12, payloadLength 12..<16,
/// sequence 16..<24, ptsMicroseconds 24..<32.
enum MessageType: UInt8 {
    case helloWindows = 0x01
    case helloIOS = 0x02
    case command = 0x03
    case state = 0x04
    case ack = 0x05
    case error = 0x06
    case videoConfig = 0x07
    case videoFrame = 0x08
    case audioConfig = 0x09
    case audioFrame = 0x0A
    case ping = 0x0B
    case pong = 0x0C
    case requestKeyframe = 0x0D
    case bye = 0x0E
}

struct FrameFlags: OptionSet {
    let rawValue: UInt16
    static let keyframe = FrameFlags(rawValue: 1 << 0)
    static let mirrored = FrameFlags(rawValue: 1 << 1)
    static let hdr = FrameFlags(rawValue: 1 << 4)

    /// Bits 2–3: 0=0°, 1=90°, 2=180°, 3=270° (sentido horário).
    static func rotation(degrees: Int) -> FrameFlags {
        let code: UInt16
        switch ((degrees % 360) + 360) % 360 {
        case 90: code = 1
        case 180: code = 2
        case 270: code = 3
        default: code = 0
        }
        return FrameFlags(rawValue: code << 2)
    }
}

struct WireFrame {
    var type: MessageType
    var flags: FrameFlags
    var sequence: UInt64
    var ptsMicroseconds: Int64
    var payload: Data
}

enum WireProtocolError: Error, LocalizedError {
    case invalidMagic
    case unsupportedVersion(UInt8)
    case invalidHeaderLength(UInt16)
    case payloadTooLarge(UInt32)
    case unknownType(UInt8)

    var errorDescription: String? {
        switch self {
        case .invalidMagic: return "Frame com magic inválido."
        case .unsupportedVersion(let v): return "Versão de protocolo não suportada: \(v)."
        case .invalidHeaderLength(let h): return "headerLength inválido: \(h)."
        case .payloadTooLarge(let n): return "Payload acima do limite defensivo: \(n) bytes."
        case .unknownType(let t): return "Tipo de mensagem desconhecido: \(t)."
        }
    }
}

enum WireProtocol {
    static let headerLength = 32
    private static let magic: [UInt8] = [0x54, 0x43, 0x41, 0x4D] // "TCAM"

    static func encode(type: MessageType, flags: FrameFlags = [],
                       sequence: UInt64, ptsMicroseconds: Int64 = 0,
                       payload: Data) -> Data {
        var data = Data(capacity: headerLength + payload.count)
        data.append(contentsOf: magic)
        data.append(UInt8(TayCamConstants.protocolVersion))
        data.append(type.rawValue)
        appendBigEndian(flags.rawValue, to: &data)
        appendBigEndian(UInt16(headerLength), to: &data)
        appendBigEndian(UInt16(0), to: &data) // reserved
        appendBigEndian(UInt32(payload.count), to: &data)
        appendBigEndian(sequence, to: &data)
        appendBigEndian(UInt64(bitPattern: ptsMicroseconds), to: &data)
        data.append(payload)
        return data
    }

    /// Tenta extrair um frame completo do início do buffer.
    /// Retorna nil se ainda faltam bytes; lança se o header for inválido.
    static func decode(from buffer: inout Data) throws -> WireFrame? {
        guard buffer.count >= headerLength else { return nil }
        let bytes = [UInt8](buffer.prefix(headerLength))
        guard Array(bytes[0..<4]) == magic else { throw WireProtocolError.invalidMagic }
        let version = bytes[4]
        guard version == UInt8(TayCamConstants.protocolVersion) else {
            throw WireProtocolError.unsupportedVersion(version)
        }
        guard let type = MessageType(rawValue: bytes[5]) else {
            throw WireProtocolError.unknownType(bytes[5])
        }
        let flags = FrameFlags(rawValue: readBigEndian(UInt16.self, bytes, at: 6))
        let declaredHeaderLength = readBigEndian(UInt16.self, bytes, at: 8)
        guard declaredHeaderLength == UInt16(headerLength) else {
            throw WireProtocolError.invalidHeaderLength(declaredHeaderLength)
        }
        let payloadLength = readBigEndian(UInt32.self, bytes, at: 12)
        guard payloadLength <= UInt32(TayCamConstants.maxPayloadLength) else {
            throw WireProtocolError.payloadTooLarge(payloadLength)
        }
        let total = headerLength + Int(payloadLength)
        guard buffer.count >= total else { return nil }
        let sequence = readBigEndian(UInt64.self, bytes, at: 16)
        let pts = Int64(bitPattern: readBigEndian(UInt64.self, bytes, at: 24))
        // NUNCA usar subdata(in:)/removeFirst aqui: removeFirst avança o
        // startIndex do Data, e no frame seguinte subdata(in: 32..<total)
        // fica fora do intervalo válido e derruba o app (era o crash logo
        // após conectar: o 1º frame, HELLO_WINDOWS, passava; o 2º,
        // REQUEST_KEYFRAME/PING, fechava o app). dropFirst/prefix são
        // relativos ao início lógico e Data(...) rebasa os índices.
        let payload = Data(buffer.dropFirst(headerLength).prefix(Int(payloadLength)))
        buffer = Data(buffer.dropFirst(total))
        return WireFrame(type: type, flags: flags, sequence: sequence,
                         ptsMicroseconds: pts, payload: payload)
    }

    private static func appendBigEndian<T: FixedWidthInteger>(_ value: T, to data: inout Data) {
        var big = value.bigEndian
        withUnsafeBytes(of: &big) { data.append(contentsOf: $0) }
    }

    private static func readBigEndian<T: FixedWidthInteger>(_ type: T.Type,
                                                            _ bytes: [UInt8], at offset: Int) -> T {
        var value: T = 0
        for i in 0..<MemoryLayout<T>.size {
            value = (value << 8) | T(bytes[offset + i])
        }
        return value
    }
}

enum JSONCoding {
    static func encode<T: Encodable>(_ value: T) -> Data {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.sortedKeys]
        do {
            return try encoder.encode(value)
        } catch {
            // NaN/Infinity num Double derruba o JSONEncoder; os modelos são
            // sanitizados antes, e aqui registramos em vez de falhar calado.
            Diagnostics.stage("erro ao codificar JSON: \(error.localizedDescription)")
            return Data("{}".utf8)
        }
    }

    static func decode<T: Decodable>(_ type: T.Type, from data: Data) -> T? {
        try? JSONDecoder().decode(type, from: data)
    }
}
