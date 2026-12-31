import Foundation

// Modelos Codable do protocolo TayCam v1 (ver protocol/PROTOCOL.md).
// Os nomes das chaves JSON são exatamente os nomes das propriedades Swift.

enum VideoCodec: String, Codable, CaseIterable {
    case h264
    case hevc
}

enum FocusMode: String, Codable, CaseIterable {
    case auto
    case locked
    case manual
}

enum ExposureMode: String, Codable, CaseIterable {
    case auto
    case locked
    case custom
}

enum WhiteBalanceMode: String, Codable, CaseIterable {
    case auto
    case locked
    case manual
}

enum StabilizationMode: String, Codable, CaseIterable {
    case off
    case standard
    case cinematic
}

/// Estado completo e autoritativo da câmera. O iPhone é a fonte da verdade:
/// toda alteração (local ou remota) termina num STATE completo novo.
struct CameraState: Codable, Equatable {
    var revision: UInt64 = 0
    var streaming: Bool = true
    var lensId: String = ""
    var formatId: String = ""
    var width: Int = 1920
    var height: Int = 1080
    var fps: Double = 30
    var codec: VideoCodec = .h264
    var bitrateBps: Int = 12_000_000
    var zoom: Double = 1.0
    var focusMode: FocusMode = .auto
    var lensPosition: Double = 0.5
    var exposureMode: ExposureMode = .auto
    var iso: Double = 100
    var shutterSeconds: Double = 1.0 / 120.0
    var whiteBalanceMode: WhiteBalanceMode = .auto
    var whiteBalanceTemperature: Double = 5200
    var whiteBalanceTint: Double = 0
    var stabilization: StabilizationMode = .standard
    var torchEnabled: Bool = false
    var torchLevel: Double = 0.5
    var rotationDegrees: Int = 0
    var mirrored: Bool = false
    var hdrEnabled: Bool = false
    var microphoneEnabled: Bool = false
    var droppedFrames: UInt64 = 0
}

/// Patch parcial de um COMMAND. Todos os campos são opcionais; só os
/// presentes são alterados. `revision`/`droppedFrames` não são comandáveis.
struct CameraStatePatch: Codable {
    var streaming: Bool?
    var lensId: String?
    var formatId: String?
    var width: Int?
    var height: Int?
    var fps: Double?
    var codec: VideoCodec?
    var bitrateBps: Int?
    var zoom: Double?
    var focusMode: FocusMode?
    var lensPosition: Double?
    var exposureMode: ExposureMode?
    var iso: Double?
    var shutterSeconds: Double?
    var whiteBalanceMode: WhiteBalanceMode?
    var whiteBalanceTemperature: Double?
    var whiteBalanceTint: Double?
    var stabilization: StabilizationMode?
    var torchEnabled: Bool?
    var torchLevel: Double?
    var rotationDegrees: Int?
    var mirrored: Bool?
    var hdrEnabled: Bool?
    var microphoneEnabled: Bool?

    func applied(to state: CameraState) -> CameraState {
        var next = state
        if let streaming { next.streaming = streaming }
        if let lensId { next.lensId = lensId }
        if let formatId { next.formatId = formatId }
        if let width { next.width = width }
        if let height { next.height = height }
        if let fps { next.fps = fps }
        if let codec { next.codec = codec }
        if let bitrateBps { next.bitrateBps = bitrateBps }
        if let zoom { next.zoom = zoom }
        if let focusMode { next.focusMode = focusMode }
        if let lensPosition { next.lensPosition = lensPosition }
        if let exposureMode { next.exposureMode = exposureMode }
        if let iso { next.iso = iso }
        if let shutterSeconds { next.shutterSeconds = shutterSeconds }
        if let whiteBalanceMode { next.whiteBalanceMode = whiteBalanceMode }
        if let whiteBalanceTemperature { next.whiteBalanceTemperature = whiteBalanceTemperature }
        if let whiteBalanceTint { next.whiteBalanceTint = whiteBalanceTint }
        if let stabilization { next.stabilization = stabilization }
        if let torchEnabled { next.torchEnabled = torchEnabled }
        if let torchLevel { next.torchLevel = torchLevel }
        if let rotationDegrees { next.rotationDegrees = rotationDegrees }
        if let mirrored { next.mirrored = mirrored }
        if let hdrEnabled { next.hdrEnabled = hdrEnabled }
        if let microphoneEnabled { next.microphoneEnabled = microphoneEnabled }
        return next
    }
}

struct FormatCapability: Codable, Identifiable, Equatable {
    var id: String
    var width: Int
    var height: Int
    var minFps: Double
    var maxFps: Double
    var hdrSupported: Bool
    var fieldOfView: Double
    var pixelFormat: String
}

struct LensCapability: Codable, Identifiable, Equatable {
    var id: String
    var name: String
    var position: String // "back" | "front" | "unspecified"
    var kind: String // ultraWide | wide | telephoto | trueDepth | other
    var hasTorch: Bool
    var minZoom: Double
    var maxZoom: Double
    var minISO: Double
    var maxISO: Double
    var minExposureSeconds: Double
    var maxExposureSeconds: Double
    var supportsFocusLock: Bool
    var supportsManualFocus: Bool
    var supportsWhiteBalanceLock: Bool
    var supportsManualWhiteBalance: Bool
    var stabilizationModes: [String]
    var formats: [FormatCapability]
}

struct Capabilities: Codable, Equatable {
    var lenses: [LensCapability]
}

struct DeviceInfo: Codable, Equatable {
    var name: String
    var model: String
    var systemVersion: String
}

struct HelloWindows: Codable {
    var protocolVersion: Int
    var appVersion: String
    var transport: String // "wifi" | "usb"
    var pairingCode: String
}

struct HelloIOS: Codable {
    var protocolVersion: Int
    var appVersion: String
    var device: DeviceInfo
    var capabilities: Capabilities
    var state: CameraState
}

struct CommandMessage: Codable {
    var commandId: String
    var origin: String
    var patch: CameraStatePatch
}

struct AckMessage: Codable {
    var commandId: String
    var revision: UInt64
    var accepted: Bool
}

struct ErrorMessage: Codable {
    var code: String
    var message: String
    var commandId: String?
}

struct VideoConfigMessage: Codable {
    var codec: VideoCodec
    var width: Int
    var height: Int
    var fps: Double
    var bitrateBps: Int
    var rotationDegrees: Int
    var mirrored: Bool
    var hdrEnabled: Bool
    var formatId: String
    /// SPS/PPS (H.264) ou VPS/SPS/PPS (HEVC), sem start codes, em base64.
    var parameterSets: [String]
}

struct AudioConfigMessage: Codable {
    var encoding: String // "pcm_s16le"
    var sampleRate: Int
    var channels: Int
    var bitsPerSample: Int
}

struct PingMessage: Codable {
    var sentAtMicroseconds: Int64
}

struct ByeMessage: Codable {
    var reason: String?
}

enum TayCamConstants {
    static let protocolVersion = 1
    static let appVersion = "0.1.3"
    static let tcpPort: UInt16 = 27016
    static let bonjourServiceType = "_taycam._tcp"
    static let maxPayloadLength = 16 * 1024 * 1024
    static let minBitrateBps = 4_000_000
    static let maxBitrateBps = 40_000_000
}
