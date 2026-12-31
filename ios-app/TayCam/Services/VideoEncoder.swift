import CoreMedia
import Foundation
import VideoToolbox

struct EncodedFrame {
    var annexBData: Data
    var parameterSets: [Data]
    var isKeyframe: Bool
    var ptsMicroseconds: Int64
}

/// Codificação de hardware via VTCompressionSession: tempo real, sem
/// B-frames (AllowFrameReordering = false), saída Annex B.
final class VideoEncoder {
    struct Configuration: Equatable {
        var codec: VideoCodec
        var width: Int
        var height: Int
        var fps: Double
        var bitrateBps: Int
        var hdrEnabled: Bool
    }

    private(set) var configuration: Configuration?
    private var session: VTCompressionSession?
    /// Sessão marcada inválida por erro do VideoToolbox (-12903 etc.):
    /// a próxima configuração/frame recria em vez de reusar a morta.
    private var sessionInvalid = false
    private var lastRecreateAttempt = Date.distantPast
    private let lock = NSLock()
    /// Serializa configure/stop/recriação (ciclo de vida) sem bloquear o
    /// callback do VideoToolbox, que só usa `lock`.
    private let lifecycleLock = NSLock()
    private var forceKeyframe = true
    private var lastParameterSets: [Data] = []
    /// Frames submetidos aguardando callback; acima do teto, descarta em
    /// vez de deixar a fila do VideoToolbox crescer até o sistema matar
    /// o app por memória (jetsam fecha o app sem crash log claro).
    private var inFlightFrames = 0
    private let maxInFlightFrames = 4

    var onEncodedFrame: ((EncodedFrame) -> Void)?
    var onError: ((String) -> Void)?
    /// Diagnóstico não-modal (recriação de sessão, dimensão real do buffer).
    var onDiagnostic: ((String) -> Void)?
    /// Encoder passou a usar as dimensões reais do pixel buffer da câmera.
    var onConfigurationChanged: ((Configuration) -> Void)?

    deinit { stop() }

    /// (Re)cria a sessão se a configuração mudou. Retorna false se o codec
    /// pedido não estiver disponível neste aparelho.
    @discardableResult
    func configure(_ config: Configuration, forceRecreate: Bool = false) -> Bool {
        lifecycleLock.lock()
        defer { lifecycleLock.unlock() }
        return configureLocked(config, forceRecreate: forceRecreate)
    }

    private func configureLocked(_ config: Configuration,
                                 forceRecreate: Bool) -> Bool {
        guard config.width > 0, config.height > 0,
              config.width <= 7680, config.height <= 4320,
              config.fps.isFinite, config.fps > 0, config.fps <= 240,
              config.bitrateBps > 0 else {
            onError?("Configuração de encoder inválida (\(config.width)x\(config.height) @ \(config.fps) fps).")
            return false
        }
        lock.lock()
        let alreadyConfigured = !forceRecreate && configuration == config
            && session != nil && !sessionInvalid
        lock.unlock()
        if alreadyConfigured { return true }
        stopLocked()
        let codecType: CMVideoCodecType = config.codec == .hevc
            ? kCMVideoCodecType_HEVC : kCMVideoCodecType_H264
        var created: VTCompressionSession?
        // O callback recebe o próprio encoder via refcon sem retenção; a
        // sessão é invalidada em stop()/deinit antes de o objeto morrer,
        // e VTCompressionSessionInvalidate garante que não há callbacks
        // depois disso.
        let refcon = Unmanaged.passUnretained(self).toOpaque()
        let status = VTCompressionSessionCreate(
            allocator: kCFAllocatorDefault,
            width: Int32(config.width),
            height: Int32(config.height),
            codecType: codecType,
            encoderSpecification: nil,
            imageBufferAttributes: nil,
            compressedDataAllocator: nil,
            outputCallback: VideoEncoder.compressionCallback,
            refcon: refcon,
            compressionSessionOut: &created)
        guard status == noErr, let created else {
            onError?("Codec \(config.codec.rawValue) indisponível neste aparelho (erro \(status)).")
            return false
        }
        applyProperties(config, to: created)
        let prepareStatus = VTCompressionSessionPrepareToEncodeFrames(created)
        guard prepareStatus == noErr else {
            VTCompressionSessionInvalidate(created)
            onError?("Encoder não preparou (erro \(prepareStatus)).")
            return false
        }
        // Só publica a sessão depois de pronta: encode() nunca enxerga
        // uma sessão pela metade.
        lock.lock()
        session = created
        configuration = config
        sessionInvalid = false
        forceKeyframe = true
        inFlightFrames = 0
        lock.unlock()
        return true
    }

    private func applyProperties(_ config: Configuration, to session: VTCompressionSession) {
        func set(_ key: CFString, _ value: CFTypeRef) {
            VTSessionSetProperty(session, key: key, value: value)
        }
        set(kVTCompressionPropertyKey_RealTime, kCFBooleanTrue)
        set(kVTCompressionPropertyKey_AllowFrameReordering, kCFBooleanFalse)
        set(kVTCompressionPropertyKey_AverageBitRate, NSNumber(value: config.bitrateBps))
        set(kVTCompressionPropertyKey_ExpectedFrameRate, NSNumber(value: config.fps))
        set(kVTCompressionPropertyKey_MaxKeyFrameIntervalDuration, NSNumber(value: 2.0))
        switch (config.codec, config.hdrEnabled) {
        case (.h264, _):
            set(kVTCompressionPropertyKey_ProfileLevel, kVTProfileLevel_H264_High_AutoLevel)
            set(kVTCompressionPropertyKey_ColorPrimaries,
                kCMFormatDescriptionColorPrimaries_ITU_R_709_2)
            set(kVTCompressionPropertyKey_TransferFunction,
                kCMFormatDescriptionTransferFunction_ITU_R_709_2)
            set(kVTCompressionPropertyKey_YCbCrMatrix,
                kCMFormatDescriptionYCbCrMatrix_ITU_R_709_2)
        case (.hevc, true):
            // HDR best-effort: Main10 + BT.2020/PQ. Se o aparelho recusar,
            // quem chama volta para SDR e o STATE reflete o valor real.
            set(kVTCompressionPropertyKey_ProfileLevel, kVTProfileLevel_HEVC_Main10_AutoLevel)
            set(kVTCompressionPropertyKey_ColorPrimaries,
                kCMFormatDescriptionColorPrimaries_ITU_R_2020)
            set(kVTCompressionPropertyKey_TransferFunction,
                kCMFormatDescriptionTransferFunction_SMPTE_ST_2084_PQ)
            set(kVTCompressionPropertyKey_YCbCrMatrix,
                kCMFormatDescriptionYCbCrMatrix_ITU_R_2020)
        case (.hevc, false):
            set(kVTCompressionPropertyKey_ProfileLevel, kVTProfileLevel_HEVC_Main_AutoLevel)
            set(kVTCompressionPropertyKey_ColorPrimaries,
                kCMFormatDescriptionColorPrimaries_ITU_R_709_2)
            set(kVTCompressionPropertyKey_TransferFunction,
                kCMFormatDescriptionTransferFunction_ITU_R_709_2)
            set(kVTCompressionPropertyKey_YCbCrMatrix,
                kCMFormatDescriptionYCbCrMatrix_ITU_R_709_2)
        }
    }

    func requestKeyframe() {
        lock.lock(); forceKeyframe = true; lock.unlock()
    }

    func encode(sampleBuffer: CMSampleBuffer) {
        guard let pixelBuffer = CMSampleBufferGetImageBuffer(sampleBuffer) else { return }
        let pts = CMSampleBufferGetPresentationTimeStamp(sampleBuffer)
        guard pts.isValid, CMTimeGetSeconds(pts).isFinite else { return }
        let duration = CMSampleBufferGetDuration(sampleBuffer)
        let bufferWidth = CVPixelBufferGetWidth(pixelBuffer)
        let bufferHeight = CVPixelBufferGetHeight(pixelBuffer)

        lock.lock()
        let currentConfig = configuration
        let invalid = sessionInvalid
        lock.unlock()
        guard let currentConfig else { return }

        // Dimensão real do buffer manda: se a câmera entrega outra
        // dimensão que a anunciada (orientação/formato), recria a sessão
        // nas dimensões reais em vez de descartar todos os frames.
        if bufferWidth != currentConfig.width || bufferHeight != currentConfig.height {
            var adapted = currentConfig
            adapted.width = bufferWidth
            adapted.height = bufferHeight
            if recreateThrottled(adapted, reason:
                "buffer real \(bufferWidth)x\(bufferHeight), encoder recriado") {
                onConfigurationChanged?(adapted)
            }
            return
        }
        if invalid {
            _ = recreateThrottled(currentConfig, reason:
                "sessão inválida, encoder recriado")
            return
        }

        lock.lock()
        guard let session, let config = configuration, !sessionInvalid,
              config.width == bufferWidth, config.height == bufferHeight,
              inFlightFrames < maxInFlightFrames else {
            lock.unlock()
            return
        }
        let force = forceKeyframe
        forceKeyframe = false
        inFlightFrames += 1
        // Segura o lock durante a submissão: stop()/configure() não podem
        // invalidar a sessão no meio de um EncodeFrame (use-after-invalidate
        // derrubava o app). A submissão é assíncrona e retorna rápido.
        var frameProperties: CFDictionary?
        if force {
            let properties: [String: Any] = [
                kVTEncodeFrameOptionKey_ForceKeyFrame as String: true,
            ]
            frameProperties = properties as CFDictionary
        }
        var infoFlags = VTEncodeInfoFlags()
        let status = VTCompressionSessionEncodeFrame(
            session, imageBuffer: pixelBuffer,
            presentationTimeStamp: pts,
            duration: duration.isValid ? duration : .invalid,
            frameProperties: frameProperties,
            sourceFrameRefcon: nil, infoFlagsOut: &infoFlags)
        if status != noErr {
            inFlightFrames = max(0, inFlightFrames - 1)
            // -12903 (kVTInvalidSessionErr) e afins: marca morta; o
            // próximo frame recria a sessão. Sem alerta modal repetido.
            sessionInvalid = true
            lock.unlock()
            onDiagnostic?("encode falhou (erro \(status)), recriando encoder")
            return
        }
        lock.unlock()
    }

    /// Recria a sessão no máximo 1x/segundo (erro persistente não vira
    /// loop de criação na fila de captura).
    private func recreateThrottled(_ config: Configuration,
                                   reason: String) -> Bool {
        let now = Date()
        lock.lock()
        let allowed = now.timeIntervalSince(lastRecreateAttempt) >= 1.0
        if allowed { lastRecreateAttempt = now }
        lock.unlock()
        guard allowed else { return false }
        onDiagnostic?(reason)
        return configure(config, forceRecreate: true)
    }

    func stop() {
        lifecycleLock.lock()
        defer { lifecycleLock.unlock() }
        stopLocked()
    }

    private func stopLocked() {
        lock.lock()
        let old = session
        session = nil
        configuration = nil
        sessionInvalid = false
        inFlightFrames = 0
        lock.unlock()
        if let old {
            VTCompressionSessionCompleteFrames(old, untilPresentationTimeStamp: .invalid)
            VTCompressionSessionInvalidate(old)
        }
    }

    // MARK: - Callback do VideoToolbox

    private static let compressionCallback: VTCompressionOutputCallback = {
        refcon, _, status, _, sampleBuffer in
        guard let refcon else { return }
        let encoder = Unmanaged<VideoEncoder>.fromOpaque(refcon).takeUnretainedValue()
        guard status == noErr, let sampleBuffer else {
            encoder.handleEncodeFailure(status)
            return
        }
        encoder.handleEncoded(sampleBuffer)
    }

    private func handleEncodeFailure(_ status: OSStatus) {
        lock.lock()
        inFlightFrames = max(0, inFlightFrames - 1)
        if status == -12903 { sessionInvalid = true }
        lock.unlock()
        onDiagnostic?("callback de encode falhou (erro \(status))")
    }

    private func handleEncoded(_ sampleBuffer: CMSampleBuffer) {
        lock.lock()
        inFlightFrames = max(0, inFlightFrames - 1)
        let config = configuration
        lock.unlock()
        guard let config,
              let formatDescription = CMSampleBufferGetFormatDescription(sampleBuffer),
              let dataBuffer = CMSampleBufferGetDataBuffer(sampleBuffer) else { return }
        let isKeyframe = Self.isKeyframe(sampleBuffer)
        let parameterSets = Self.parameterSets(from: formatDescription, codec: config.codec)
        lock.lock()
        if !parameterSets.isEmpty { lastParameterSets = parameterSets }
        let cachedSets = lastParameterSets
        lock.unlock()
        guard let avccData = Self.copyData(from: dataBuffer) else { return }
        var annexB = Data()
        if isKeyframe {
            for set in parameterSets {
                annexB.append(contentsOf: [0, 0, 0, 1])
                annexB.append(set)
            }
        }
        annexB.append(Self.convertAVCCToAnnexB(avccData))
        let pts = CMSampleBufferGetPresentationTimeStamp(sampleBuffer)
        let ptsSeconds = CMTimeGetSeconds(pts)
        // Int64(NaN) é trap: PTS inválido vira 0, nunca crash.
        let ptsMicroseconds = ptsSeconds.isFinite
            ? Int64((ptsSeconds * 1_000_000).rounded()) : 0
        onEncodedFrame?(EncodedFrame(annexBData: annexB,
                                     parameterSets: parameterSets.isEmpty ? cachedSets : parameterSets,
                                     isKeyframe: isKeyframe,
                                     ptsMicroseconds: ptsMicroseconds))
    }

    private static func isKeyframe(_ sampleBuffer: CMSampleBuffer) -> Bool {
        guard let attachments = CMSampleBufferGetSampleAttachmentsArray(
                sampleBuffer, createIfNecessary: false) as? [[CFString: Any]],
              let first = attachments.first else { return true }
        if let notSync = first[kCMSampleAttachmentKey_NotSync] as? Bool {
            return !notSync
        }
        return true
    }

    private static func parameterSets(from description: CMVideoFormatDescription,
                                      codec: VideoCodec) -> [Data] {
        var sets: [Data] = []
        var count = 0
        // Primeira chamada só para descobrir quantos parameter sets existem.
        switch codec {
        case .h264:
            var pointer: UnsafePointer<UInt8>?
            var size = 0
            var nalHeaderLength: Int32 = 0
            let status = CMVideoFormatDescriptionGetH264ParameterSetAtIndex(
                description, parameterSetIndex: 0,
                parameterSetPointerOut: &pointer, parameterSetSizeOut: &size,
                parameterSetCountOut: &count, nalUnitHeaderLengthOut: &nalHeaderLength)
            guard status == noErr else { return [] }
            for index in 0..<count {
                var setPointer: UnsafePointer<UInt8>?
                var setSize = 0
                if CMVideoFormatDescriptionGetH264ParameterSetAtIndex(
                    description, parameterSetIndex: index,
                    parameterSetPointerOut: &setPointer, parameterSetSizeOut: &setSize,
                    parameterSetCountOut: nil, nalUnitHeaderLengthOut: nil) == noErr,
                   let setPointer, setSize > 0 {
                    sets.append(Data(bytes: setPointer, count: setSize))
                }
            }
        case .hevc:
            var pointer: UnsafePointer<UInt8>?
            var size = 0
            var nalHeaderLength: Int32 = 0
            let status = CMVideoFormatDescriptionGetHEVCParameterSetAtIndex(
                description, parameterSetIndex: 0,
                parameterSetPointerOut: &pointer, parameterSetSizeOut: &size,
                parameterSetCountOut: &count, nalUnitHeaderLengthOut: &nalHeaderLength)
            guard status == noErr else { return [] }
            for index in 0..<count {
                var setPointer: UnsafePointer<UInt8>?
                var setSize = 0
                if CMVideoFormatDescriptionGetHEVCParameterSetAtIndex(
                    description, parameterSetIndex: index,
                    parameterSetPointerOut: &setPointer, parameterSetSizeOut: &setSize,
                    parameterSetCountOut: nil, nalUnitHeaderLengthOut: nil) == noErr,
                   let setPointer, setSize > 0 {
                    sets.append(Data(bytes: setPointer, count: setSize))
                }
            }
        }
        return sets
    }

    private static func copyData(from blockBuffer: CMBlockBuffer) -> Data? {
        let length = CMBlockBufferGetDataLength(blockBuffer)
        guard length > 0 else { return nil }
        var data = Data(count: length)
        let status = data.withUnsafeMutableBytes { rawBuffer -> OSStatus in
            guard let base = rawBuffer.baseAddress else { return -1 }
            return CMBlockBufferCopyDataBytes(blockBuffer, atOffset: 0,
                                              dataLength: length, destination: base)
        }
        return status == noErr ? data : nil
    }

    /// AVCC (NALs prefixadas por comprimento u32 BE) → Annex B (start codes).
    static func convertAVCCToAnnexB(_ data: Data) -> Data {
        var output = Data(capacity: data.count + 16)
        var offset = 0
        while offset + 4 <= data.count {
            let length = data.withUnsafeBytes { raw -> Int in
                let bytes = raw.bindMemory(to: UInt8.self)
                return Int(bytes[offset]) << 24 | Int(bytes[offset + 1]) << 16
                    | Int(bytes[offset + 2]) << 8 | Int(bytes[offset + 3])
            }
            offset += 4
            guard length > 0, offset + length <= data.count else { break }
            output.append(contentsOf: [0, 0, 0, 1])
            output.append(Data(data.dropFirst(offset).prefix(length)))
            offset += length
        }
        return output
    }
}
