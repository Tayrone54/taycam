import SwiftUI

struct ContentView: View {
    @EnvironmentObject private var viewModel: AppViewModel
    @Environment(\.scenePhase) private var scenePhase

    var body: some View {
        ZStack {
            NavigationStack {
                VStack(spacing: 0) {
                    preview
                    statusBar
                    ControlsView()
                }
                .navigationTitle("TCam v\(TayCamConstants.appVersion)")
                .navigationBarTitleDisplayMode(.inline)
                .toolbar {
                    ToolbarItem(placement: .principal) {
                        HStack(spacing: 8) {
                            Image("Logo")
                                .resizable()
                                .frame(width: 28, height: 28)
                                .clipShape(RoundedRectangle(cornerRadius: 6))
                            Text("TCam v\(TayCamConstants.appVersion)")
                                .font(.headline)
                        }
                    }
                    ToolbarItem(placement: .topBarTrailing) {
                        Button {
                            viewModel.blackScreenEnabled = true
                        } label: {
                            Label("Tela Preta", systemImage: "moon.fill")
                        }
                    }
                }
            }
            if viewModel.blackScreenEnabled {
                blackScreen
            }
        }
        .onAppear { viewModel.start() }
        .onChange(of: scenePhase) { phase in
            if phase == .active { viewModel.ensureRunning() }
        }
        .alert("TCam", isPresented: Binding(
            get: { viewModel.errorMessage != nil },
            set: { if !$0 { viewModel.errorMessage = nil } })) {
            Button("OK", role: .cancel) { viewModel.errorMessage = nil }
        } message: {
            Text(viewModel.errorMessage ?? "")
        }
    }

    private var preview: some View {
        ZStack(alignment: .bottomLeading) {
            CameraPreviewView(session: viewModel.camera.session,
                              rotationDegrees: viewModel.state.rotationDegrees,
                              mirrored: viewModel.state.mirrored)
                .aspectRatio(16.0 / 9.0, contentMode: .fit)
                .background(Color.black)
            Text("\(viewModel.state.width)×\(viewModel.state.height) · "
                 + "\(Int(viewModel.state.fps)) fps · \(viewModel.state.codec.rawValue.uppercased())")
                .font(.caption.monospacedDigit())
                .padding(6)
                .background(.black.opacity(0.55), in: RoundedRectangle(cornerRadius: 6))
                .foregroundStyle(.white)
                .padding(8)
        }
    }

    private var statusBar: some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 8) {
                Circle()
                    .fill(viewModel.isClientConnected ? Color.green : Color.orange)
                    .frame(width: 10, height: 10)
                Text(viewModel.connectionStatus)
                    .font(.subheadline.weight(.semibold))
                    .lineLimit(2)
                    .minimumScaleFactor(0.8)
                Spacer()
                if let transport = viewModel.transport {
                    Text(transport == "usb" ? "USB" : "Wi-Fi")
                        .font(.caption.weight(.bold))
                        .padding(.horizontal, 8).padding(.vertical, 3)
                        .background(Color.accentColor.opacity(0.25), in: Capsule())
                }
            }
            HStack(spacing: 14) {
                metric("FPS real", String(format: "%.0f", viewModel.measuredFps))
                metric("Bitrate", String(format: "%.1f Mbps", viewModel.measuredBitrateMbps))
                metric("Descartados", "\(viewModel.droppedFrames)")
                metric("Bateria", viewModel.batteryLevel >= 0
                       ? "\(Int(viewModel.batteryLevel * 100))%" : "—")
                metric("Térmica", viewModel.thermalDescription)
            }
            pairingRow
            diagnosticsRow
        }
        .padding(12)
        .background(Color(.secondarySystemBackground))
    }

    private var pairingRow: some View {
        // IP e código NUNCA truncam: botão em linha própria e fontes que
        // encolhem em vez de cortar com "...".
        VStack(alignment: .leading, spacing: 8) {
            HStack(alignment: .top, spacing: 12) {
                if let qr = DeviceUtilities.qrCodeImage(for: viewModel.pairingURI, size: 240) {
                    Image(uiImage: qr)
                        .interpolation(.none)
                        .resizable()
                        .frame(width: 72, height: 72)
                        .background(Color.white)
                        .clipShape(RoundedRectangle(cornerRadius: 8))
                }
                VStack(alignment: .leading, spacing: 4) {
                    Text("IP: \(viewModel.localIPAddress ?? "sem Wi-Fi"):\(TayCamConstants.tcpPort)")
                        .font(.subheadline.monospaced())
                        .lineLimit(1)
                        .minimumScaleFactor(0.7)
                        .allowsTightening(true)
                    Text("Código: \(viewModel.pairingCode)")
                        .font(.title2.weight(.bold).monospaced())
                        .lineLimit(1)
                        .minimumScaleFactor(0.7)
                        .allowsTightening(true)
                    Text("No Windows, escaneie o QR ou digite IP + código. "
                         + "Via USB o IP não é necessário.")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
                .frame(maxWidth: .infinity, alignment: .leading)
            }
            Button("Novo código") { viewModel.regeneratePairingCode() }
                .buttonStyle(.bordered)
        }
    }

    /// Diagnóstico visível: se o app fechou sozinho, a última etapa da
    /// sessão anterior e as linhas recentes do log aparecem aqui.
    private var diagnosticsRow: some View {
        VStack(alignment: .leading, spacing: 2) {
            if let previous = viewModel.previousStage {
                Text("Última etapa antes de fechar: \(previous)")
                    .font(.caption.weight(.semibold))
                    .foregroundStyle(.orange)
            }
            ForEach(Array(viewModel.diagnosticLog.suffix(4).enumerated()),
                    id: \.offset) { _, line in
                Text(line)
                    .font(.caption2.monospaced())
                    .foregroundStyle(.secondary)
                    .lineLimit(2)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
    }

    private func metric(_ title: String, _ value: String) -> some View {
        VStack(alignment: .leading, spacing: 1) {
            Text(title).font(.caption2).foregroundStyle(.secondary)
                .lineLimit(1).minimumScaleFactor(0.7)
            Text(value).font(.caption.weight(.semibold).monospacedDigit())
                .lineLimit(1).minimumScaleFactor(0.7)
        }
    }

    /// Tela Preta / OLED Saver: apaga a tela (overlay preto) mantendo a
    /// câmera e a transmissão ativas. Toque para sair.
    private var blackScreen: some View {
        Color.black
            .ignoresSafeArea()
            .overlay(alignment: .bottom) {
                Text("Tela Preta ativa — toque para voltar")
                    .font(.caption)
                    .foregroundStyle(.white.opacity(0.35))
                    .padding(.bottom, 24)
            }
            .onTapGesture { viewModel.blackScreenEnabled = false }
    }
}
