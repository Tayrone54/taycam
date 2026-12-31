import AVFoundation
import CoreMedia
import Foundation

/// Descobre lentes físicas e formatos reais do aparelho.
/// Nenhuma resolução/FPS é inventada: tudo vem de AVCaptureDevice.Format.
final class CapabilityDiscovery {
    /// Mapa formatId → (device, format) para aplicar a seleção depois.
    private(set) var formatIndex: [String: (device: AVCaptureDevice, format: AVCaptureDevice.Format)] = [:]
    private(set) var deviceIndex: [String: AVCaptureDevice] = [:]

    func discover() -> Capabilities {
        let deviceTypes: [AVCaptureDevice.DeviceType] = [
            .builtInUltraWideCamera,
            .builtInWideAngleCamera,
            .builtInTelephotoCamera,
            .builtInTrueDepthCamera,
        ]
        let session = AVCaptureDevice.DiscoverySession(
            deviceTypes: deviceTypes, mediaType: .video, position: .unspecified)
        var lenses: [LensCapability] = []
        formatIndex.removeAll()
        deviceIndex.removeAll()
        for device in session.devices {
            deviceIndex[device.uniqueID] = device
            var formats: [FormatCapability] = []
            for (index, format) in device.formats.enumerated() {
                let description = format.formatDescription
                let dimensions = CMVideoFormatDescriptionGetDimensions(description)
                let maxFps = format.videoSupportedFrameRateRanges.map(\.maxFrameRate).max() ?? 0
                let minFps = format.videoSupportedFrameRateRanges.map(\.minFrameRate).min() ?? 0
                guard dimensions.width > 0, dimensions.height > 0, maxFps >= 24 else { continue }
                let pixelFormat = Self.fourCCString(CMFormatDescriptionGetMediaSubType(description))
                let formatId = "\(device.uniqueID)|\(dimensions.width)x\(dimensions.height)"
                    + "|\(Int(maxFps.rounded()))|\(pixelFormat)|\(format.isVideoHDRSupported ? 1 : 0)|\(index)"
                formatIndex[formatId] = (device, format)
                formats.append(FormatCapability(
                    id: formatId,
                    width: Int(dimensions.width),
                    height: Int(dimensions.height),
                    minFps: Self.finite(minFps),
                    maxFps: Self.finite(maxFps),
                    hdrSupported: format.isVideoHDRSupported,
                    fieldOfView: Self.finite(Double(format.videoFieldOfView)),
                    pixelFormat: pixelFormat))
            }
            guard !formats.isEmpty else { continue }
            lenses.append(LensCapability(
                id: device.uniqueID,
                name: device.localizedName,
                position: Self.positionString(device.position),
                kind: Self.kindString(device.deviceType, position: device.position),
                hasTorch: device.hasTorch,
                minZoom: Self.finite(Double(device.minAvailableVideoZoomFactor)),
                maxZoom: Self.finite(Double(device.maxAvailableVideoZoomFactor)),
                minISO: Self.finite(Double(device.activeFormat.minISO)),
                maxISO: Self.finite(Double(device.activeFormat.maxISO)),
                minExposureSeconds: Self.finiteSeconds(device.activeFormat.minExposureDuration),
                maxExposureSeconds: Self.finiteSeconds(device.activeFormat.maxExposureDuration),
                supportsFocusLock: device.isFocusModeSupported(.locked),
                supportsManualFocus: device.isFocusModeSupported(.locked),
                supportsWhiteBalanceLock: device.isWhiteBalanceModeSupported(.locked),
                supportsManualWhiteBalance: device.isWhiteBalanceModeSupported(.locked),
                stabilizationModes: Self.stabilizationModes(for: device),
                formats: formats.sorted {
                    ($0.width * $0.height, $0.maxFps) < ($1.width * $1.height, $1.maxFps)
                }))
        }
        // Traseiras primeiro (wide antes das demais), frontal por último.
        lenses.sort {
            let rank: (LensCapability) -> Int = { lens in
                if lens.position == "front" { return 10 }
                switch lens.kind {
                case "wide": return 0
                case "ultraWide": return 1
                case "telephoto": return 2
                default: return 3
                }
            }
            return rank($0) < rank($1)
        }
        return Capabilities(lenses: lenses)
    }

    /// Double não-finito derruba o JSONEncoder do HELLO_IOS; vira 0.
    private static func finite(_ value: Double) -> Double {
        value.isFinite ? value : 0
    }

    private static func finiteSeconds(_ time: CMTime) -> Double {
        let seconds = CMTimeGetSeconds(time)
        return seconds.isFinite && seconds > 0 ? seconds : 0
    }

    static func fourCCString(_ code: FourCharCode) -> String {
        let bytes: [UInt8] = [
            UInt8((code >> 24) & 0xFF), UInt8((code >> 16) & 0xFF),
            UInt8((code >> 8) & 0xFF), UInt8(code & 0xFF),
        ]
        return String(bytes: bytes, encoding: .ascii) ?? "????"
    }

    private static func positionString(_ position: AVCaptureDevice.Position) -> String {
        switch position {
        case .back: return "back"
        case .front: return "front"
        default: return "unspecified"
        }
    }

    private static func kindString(_ type: AVCaptureDevice.DeviceType,
                                   position: AVCaptureDevice.Position) -> String {
        switch type {
        case .builtInUltraWideCamera: return "ultraWide"
        case .builtInWideAngleCamera: return position == .front ? "wideFront" : "wide"
        case .builtInTelephotoCamera: return "telephoto"
        case .builtInTrueDepthCamera: return "trueDepth"
        default: return "other"
        }
    }

    private static func stabilizationModes(for device: AVCaptureDevice) -> [String] {
        // AVCaptureVideoStabilizationMode não tem API pública de consulta por
        // modo; a disponibilidade real é confirmada ao aplicar na conexão
        // (isVideoStabilizationSupported). Anunciamos os modos que o iOS 16
        // conhece e o CameraService degrada com segurança se não suportar.
        var modes = ["off"]
        if device.activeFormat.isVideoStabilizationModeSupported(.standard) {
            modes.append("standard")
        }
        if device.activeFormat.isVideoStabilizationModeSupported(.cinematic) {
            modes.append("cinematic")
        }
        return modes
    }
}
