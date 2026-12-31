import SwiftUI

/// Todos os controles sincronizados. Qualquer mudança aqui passa pelo
/// mesmo caminho de aplicação de um COMMAND vindo do Windows e gera STATE.
struct ControlsView: View {
    @EnvironmentObject private var viewModel: AppViewModel

    var body: some View {
        Form {
            lensSection
            imageSection
            manualSection
            outputSection
        }
    }

    // MARK: - Lente / resolução / FPS (derivados dos formatos reais)

    private var lensSection: some View {
        Section("Câmera") {
            menuPicker("Lente", selection: binding(
                get: { viewModel.state.lensId },
                set: { viewModel.apply(patch: CameraStatePatch(lensId: $0), origin: "ios") })) {
                ForEach(viewModel.capabilities.lenses) { lens in
                    Text(lens.name).tag(lens.id)
                }
            }
            menuPicker("Resolução", selection: binding(
                get: { "\(viewModel.state.width)x\(viewModel.state.height)" },
                set: { value in
                    let parts = value.split(separator: "x").compactMap { Int($0) }
                    if parts.count == 2 {
                        viewModel.apply(patch: CameraStatePatch(
                            width: parts[0], height: parts[1]), origin: "ios")
                    }
                })) {
                ForEach(Array(viewModel.resolutionOptions.enumerated()), id: \.offset) { _, option in
                    Text(resolutionLabel(option.width, option.height))
                        .tag("\(option.width)x\(option.height)")
                }
            }
            menuPicker("FPS", selection: binding(
                get: { viewModel.state.fps },
                set: { viewModel.apply(patch: CameraStatePatch(fps: $0), origin: "ios") })) {
                ForEach(viewModel.fpsOptions, id: \.self) { fps in
                    Text("\(Int(fps)) fps").tag(fps)
                }
            }
            menuPicker("Codec", selection: binding(
                get: { viewModel.state.codec },
                set: { viewModel.apply(patch: CameraStatePatch(codec: $0), origin: "ios") })) {
                Text("H.264 (compatível)").tag(VideoCodec.h264)
                Text("HEVC (menor bitrate)").tag(VideoCodec.hevc)
            }
            sliderRow(title: "Bitrate",
                      value: Double(viewModel.state.bitrateBps) / 1_000_000,
                      range: 4...40, format: "%.0f Mbps") { mbps in
                viewModel.applyContinuous(patch: CameraStatePatch(
                    bitrateBps: Int(mbps * 1_000_000)))
            }
            Toggle("HDR (se o formato suportar)", isOn: binding(
                get: { viewModel.state.hdrEnabled },
                set: { viewModel.apply(patch: CameraStatePatch(hdrEnabled: $0), origin: "ios") }))
            Toggle("Transmitir vídeo", isOn: binding(
                get: { viewModel.state.streaming },
                set: { viewModel.apply(patch: CameraStatePatch(streaming: $0), origin: "ios") }))
            Toggle("Microfone do iPhone", isOn: binding(
                get: { viewModel.state.microphoneEnabled },
                set: { viewModel.setMicrophoneEnabled($0) }))
        }
    }

    private var imageSection: some View {
        Section("Imagem") {
            if let lens = viewModel.currentLens {
                sliderRow(title: "Zoom", value: viewModel.state.zoom,
                          range: lens.minZoom...max(lens.maxZoom, lens.minZoom + 0.1),
                          format: "%.1fx") { zoom in
                    viewModel.applyContinuous(patch: CameraStatePatch(zoom: zoom))
                }
            }
            menuPicker("Estabilização", selection: binding(
                get: { viewModel.state.stabilization },
                set: { viewModel.apply(patch: CameraStatePatch(stabilization: $0), origin: "ios") })) {
                Text("Desligada").tag(StabilizationMode.off)
                Text("Padrão").tag(StabilizationMode.standard)
                Text("Cinematográfica").tag(StabilizationMode.cinematic)
            }
            if viewModel.currentLens?.hasTorch == true {
                Toggle("Lanterna", isOn: binding(
                    get: { viewModel.state.torchEnabled },
                    set: { viewModel.apply(patch: CameraStatePatch(torchEnabled: $0), origin: "ios") }))
                if viewModel.state.torchEnabled {
                    sliderRow(title: "Intensidade", value: viewModel.state.torchLevel,
                              range: 0.01...1.0, format: "%.0f%%", scale: 100) { level in
                        viewModel.applyContinuous(patch: CameraStatePatch(torchLevel: level))
                    }
                }
            }
        }
    }

    private var manualSection: some View {
        Section("Manual") {
            menuPicker("Foco", selection: binding(
                get: { viewModel.state.focusMode },
                set: { viewModel.apply(patch: CameraStatePatch(focusMode: $0), origin: "ios") })) {
                Text("Automático").tag(FocusMode.auto)
                Text("Travado").tag(FocusMode.locked)
                Text("Manual").tag(FocusMode.manual)
            }
            if viewModel.state.focusMode == .manual {
                sliderRow(title: "Distância focal", value: viewModel.state.lensPosition,
                          range: 0...1, format: "%.2f") { position in
                    viewModel.applyContinuous(patch: CameraStatePatch(lensPosition: position))
                }
            }
            menuPicker("Exposição", selection: binding(
                get: { viewModel.state.exposureMode },
                set: { viewModel.apply(patch: CameraStatePatch(exposureMode: $0), origin: "ios") })) {
                Text("Automática").tag(ExposureMode.auto)
                Text("Travada").tag(ExposureMode.locked)
                Text("Manual (ISO/obturador)").tag(ExposureMode.custom)
            }
            if viewModel.state.exposureMode == .custom, let lens = viewModel.currentLens {
                sliderRow(title: "ISO", value: viewModel.state.iso,
                          range: lens.minISO...max(lens.maxISO, lens.minISO + 1),
                          format: "%.0f") { iso in
                    viewModel.applyContinuous(patch: CameraStatePatch(iso: iso))
                }
                sliderRow(title: "Obturador", value: viewModel.state.shutterSeconds * 1000,
                          range: 0.1...100, format: "%.1f ms") { milliseconds in
                    viewModel.applyContinuous(patch: CameraStatePatch(
                        shutterSeconds: milliseconds / 1000))
                }
            }
            menuPicker("Balanço de branco", selection: binding(
                get: { viewModel.state.whiteBalanceMode },
                set: { viewModel.apply(patch: CameraStatePatch(whiteBalanceMode: $0), origin: "ios") })) {
                Text("Automático").tag(WhiteBalanceMode.auto)
                Text("Travado").tag(WhiteBalanceMode.locked)
                Text("Manual").tag(WhiteBalanceMode.manual)
            }
            if viewModel.state.whiteBalanceMode == .manual {
                sliderRow(title: "Temperatura", value: viewModel.state.whiteBalanceTemperature,
                          range: 2000...10000, format: "%.0f K") { temperature in
                    viewModel.applyContinuous(patch: CameraStatePatch(
                        whiteBalanceTemperature: temperature))
                }
                sliderRow(title: "Matiz (tint)", value: viewModel.state.whiteBalanceTint,
                          range: -150...150, format: "%.0f") { tint in
                    viewModel.applyContinuous(patch: CameraStatePatch(whiteBalanceTint: tint))
                }
            }
        }
    }

    private var outputSection: some View {
        Section("Saída") {
            menuPicker("Rotação", selection: binding(
                get: { viewModel.state.rotationDegrees },
                set: { viewModel.apply(patch: CameraStatePatch(rotationDegrees: $0), origin: "ios") })) {
                Text("0°").tag(0)
                Text("90°").tag(90)
                Text("180°").tag(180)
                Text("270°").tag(270)
            }
            Toggle("Espelhar", isOn: binding(
                get: { viewModel.state.mirrored },
                set: { viewModel.apply(patch: CameraStatePatch(mirrored: $0), origin: "ios") }))
        }
    }

    // MARK: - Helpers

    private func resolutionLabel(_ width: Int, _ height: Int) -> String {
        switch (width, height) {
        case (3840, 2160): return "4K (3840×2160)"
        case (1920, 1080): return "1080p (1920×1080)"
        case (1280, 720): return "720p (1280×720)"
        default: return "\(width)×\(height)"
        }
    }


    /// Picker com título em cima e valor em largura total: o valor
    /// selecionado (resolução, codec, lente) nunca trunca com "...".
    private func menuPicker<Value: Hashable, Content: View>(
        _ title: String, selection: Binding<Value>,
        @ViewBuilder content: () -> Content) -> some View {
        VStack(alignment: .leading, spacing: 2) {
            Text(title)
            Picker(title, selection: selection, content: content)
                .labelsHidden()
                .pickerStyle(.menu)
                .frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    private func binding<Value>(get: @escaping () -> Value,
                                set: @escaping (Value) -> Void) -> Binding<Value> {
        Binding(get: get, set: set)
    }

    private func sliderRow(title: String, value: Double, range: ClosedRange<Double>,
                           format: String, scale: Double = 1,
                           onChange: @escaping (Double) -> Void) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack {
                Text(title)
                Spacer()
                Text(String(format: format, value * scale))
                    .foregroundStyle(.secondary)
                    .monospacedDigit()
            }
            Slider(value: Binding(get: { min(max(value.isFinite ? value : range.lowerBound, range.lowerBound), range.upperBound) }, set: onChange), in: range)
        }
    }
}
