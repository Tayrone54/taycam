import CoreImage
import Foundation
import UIKit

enum DeviceUtilities {
    /// IP IPv4 da interface Wi-Fi (en0), ou nil se não estiver em Wi-Fi.
    static func wifiIPAddress() -> String? {
        var address: String?
        var interfaces: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&interfaces) == 0, let first = interfaces else { return nil }
        defer { freeifaddrs(interfaces) }
        var pointer: UnsafeMutablePointer<ifaddrs>? = first
        while let current = pointer {
            let interface = current.pointee
            let name = String(cString: interface.ifa_name)
            if name == "en0", let addr = interface.ifa_addr,
               addr.pointee.sa_family == UInt8(AF_INET) {
                var hostname = [CChar](repeating: 0, count: Int(NI_MAXHOST))
                let result = getnameinfo(addr, socklen_t(addr.pointee.sa_len),
                                         &hostname, socklen_t(hostname.count),
                                         nil, 0, NI_NUMERICHOST)
                if result == 0 {
                    address = String(cString: hostname)
                }
            }
            pointer = interface.ifa_next
        }
        return address
    }

    /// QR Code (CoreImage) com a URI de pareamento do protocolo.
    static func qrCodeImage(for string: String, size: CGFloat = 220) -> UIImage? {
        guard let filter = CIFilter(name: "CIQRCodeGenerator") else { return nil }
        filter.setValue(Data(string.utf8), forKey: "inputMessage")
        filter.setValue("M", forKey: "inputCorrectionLevel")
        guard let output = filter.outputImage else { return nil }
        let scale = size / max(output.extent.width, 1)
        let scaled = output.transformed(by: CGAffineTransform(scaleX: scale, y: scale))
        let context = CIContext()
        guard let cgImage = context.createCGImage(scaled, from: scaled.extent) else { return nil }
        return UIImage(cgImage: cgImage)
    }

    static func pairingURI(host: String, code: String) -> String {
        "taycam://connect?host=\(host)&port=\(TayCamConstants.tcpPort)&code=\(code)"
    }

    static func makePairingCode() -> String {
        String(format: "%06d", Int.random(in: 0...999_999))
    }

    static var deviceInfo: DeviceInfo {
        DeviceInfo(name: UIDevice.current.name,
                   model: UIDevice.current.model,
                   systemVersion: UIDevice.current.systemVersion)
    }

    static var thermalStateDescription: String {
        switch ProcessInfo.processInfo.thermalState {
        case .nominal: return "Normal"
        case .fair: return "Morno"
        case .serious: return "Quente"
        case .critical: return "Crítico"
        @unknown default: return "Desconhecido"
        }
    }
}

enum HostClock {
    /// Microssegundos no relógio host (mach_absolute_time convertido).
    /// Vídeo usa o PTS de captura (mesma base) e áudio usa este relógio,
    /// então os dois compartilham a mesma linha do tempo.
    static func nowMicroseconds() -> Int64 {
        var info = mach_timebase_info_data_t()
        mach_timebase_info(&info)
        let ticks = mach_absolute_time()
        let nanoseconds = ticks * UInt64(info.numer) / UInt64(max(info.denom, 1))
        return Int64(nanoseconds / 1000)
    }
}
