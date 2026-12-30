import AVFoundation
import SwiftUI

/// Preview ao vivo refletindo rotação e espelhamento do STATE.
/// (Os pixels transmitidos vão sem rotação; o Windows aplica os metadados.)
struct CameraPreviewView: UIViewRepresentable {
    let session: AVCaptureSession
    var rotationDegrees: Int
    var mirrored: Bool

    func makeUIView(context: Context) -> PreviewView {
        let view = PreviewView()
        view.previewLayer.session = session
        view.previewLayer.videoGravity = .resizeAspectFill
        return view
    }

    func updateUIView(_ uiView: PreviewView, context: Context) {
        guard let connection = uiView.previewLayer.connection else { return }
        if connection.isVideoMirroringSupported {
            connection.automaticallyAdjustsVideoMirroring = false
            connection.isVideoMirrored = mirrored
        }
        if connection.isVideoOrientationSupported {
            switch rotationDegrees {
            case 90: connection.videoOrientation = .landscapeRight
            case 180: connection.videoOrientation = .portraitUpsideDown
            case 270: connection.videoOrientation = .landscapeLeft
            default: connection.videoOrientation = .portrait
            }
        }
    }

    final class PreviewView: UIView {
        override class var layerClass: AnyClass { AVCaptureVideoPreviewLayer.self }
        var previewLayer: AVCaptureVideoPreviewLayer {
            // layerClass garante o tipo; o fallback evita force unwrap.
            (layer as? AVCaptureVideoPreviewLayer) ?? AVCaptureVideoPreviewLayer()
        }
    }
}
