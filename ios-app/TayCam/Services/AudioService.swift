import AVFoundation
import Foundation

/// Microfone via AVAudioEngine, convertido para PCM s16le interleaved
/// 48 kHz (canais conforme a entrada: 1 ou 2). PTS no relógio host,
/// mesma base do vídeo, para sincronia A/V no Windows.
final class AudioService {
    struct Configuration: Equatable {
        var sampleRate: Int = 48_000
        var channels: Int = 1
    }

    private let engine = AVAudioEngine()
    private var converter: AVAudioConverter?
    private(set) var configuration: Configuration?
    private(set) var isRunning = false

    var onAudioFrame: ((_ pcmData: Data, _ ptsMicroseconds: Int64) -> Void)?
    var onError: ((String) -> Void)?

    func start() {
        guard !isRunning else { return }
        do {
            let audioSession = AVAudioSession.sharedInstance()
            try audioSession.setCategory(.playAndRecord, mode: .videoRecording,
                                         options: [.defaultToSpeaker, .allowBluetooth])
            try audioSession.setActive(true)
        } catch {
            onError?("Não foi possível ativar a sessão de áudio: \(error.localizedDescription)")
            return
        }
        let input = engine.inputNode
        let inputFormat = input.outputFormat(forBus: 0)
        guard inputFormat.sampleRate > 0, inputFormat.channelCount > 0 else {
            onError?("Microfone indisponível neste aparelho.")
            return
        }
        let channels = min(Int(inputFormat.channelCount), 2)
        guard let outputFormat = AVAudioFormat(
            commonFormat: .pcmFormatInt16, sampleRate: 48_000,
            channels: AVAudioChannelCount(channels), interleaved: true),
              let converter = AVAudioConverter(from: inputFormat, to: outputFormat) else {
            onError?("Não foi possível criar o conversor de áudio.")
            return
        }
        self.converter = converter
        configuration = Configuration(sampleRate: 48_000, channels: channels)
        input.removeTap(onBus: 0)
        // format nil = formato de hardware do nó. Passar um formato que
        // diverge do hardware levanta NSException no installTap e fecha
        // o app; o conversor é (re)criado a partir do formato real do
        // buffer em convert().
        input.installTap(onBus: 0, bufferSize: 1024, format: nil) { [weak self] buffer, _ in
            self?.convert(buffer, outputFormat: outputFormat)
        }
        engine.prepare()
        do {
            try engine.start()
            isRunning = true
        } catch {
            input.removeTap(onBus: 0)
            onError?("Não foi possível iniciar o microfone: \(error.localizedDescription)")
        }
    }

    func stop() {
        guard isRunning else { return }
        engine.inputNode.removeTap(onBus: 0)
        engine.stop()
        isRunning = false
        configuration = nil
        converter = nil
    }

    private func convert(_ buffer: AVAudioPCMBuffer, outputFormat: AVAudioFormat) {
        if converter == nil || converter?.inputFormat != buffer.format {
            converter = AVAudioConverter(from: buffer.format, to: outputFormat)
        }
        guard let converter else { return }
        let ratio = outputFormat.sampleRate / buffer.format.sampleRate
        let capacity = AVAudioFrameCount(Double(buffer.frameLength) * ratio) + 64
        guard let output = AVAudioPCMBuffer(pcmFormat: outputFormat,
                                            frameCapacity: capacity) else { return }
        var fed = false
        var conversionError: NSError?
        let status = converter.convert(to: output, error: &conversionError) { _, outStatus in
            if fed {
                outStatus.pointee = .noDataNow
                return nil
            }
            fed = true
            outStatus.pointee = .haveData
            return buffer
        }
        guard status != .error, output.frameLength > 0,
              let channelData = output.int16ChannelData else { return }
        // Formato interleaved: um único buffer com todos os canais.
        let byteCount = Int(output.frameLength) * Int(outputFormat.channelCount)
            * MemoryLayout<Int16>.size
        let data = Data(bytes: channelData[0], count: byteCount)
        onAudioFrame?(data, HostClock.nowMicroseconds())
    }
}
