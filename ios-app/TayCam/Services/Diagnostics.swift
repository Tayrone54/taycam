import Foundation

/// Diagnóstico embutido: grava a última etapa do handshake/streaming e um
/// log curto no UserDefaults. Se o app fechar sozinho, ao reabrir a tela
/// mostra "Última etapa antes de fechar: X", dizendo exatamente onde parou
/// sem precisar do log .ips.
enum Diagnostics {
    private static let stageKey = "taycam.diag.lastStage"
    private static let logKey = "taycam.diag.log"
    private static let maxLogLines = 40
    private static let lock = NSLock()
    private static var lines: [String] = {
        UserDefaults.standard.stringArray(forKey: logKey) ?? []
    }()

    /// Etapa gravada na sessão anterior (antes desta abertura).
    static var previousStage: String? {
        UserDefaults.standard.string(forKey: stageKey)
    }

    static var logLines: [String] {
        lock.lock(); defer { lock.unlock() }
        return lines
    }

    /// Registra uma etapa (persistida na hora, sobrevive a crash).
    static func stage(_ stage: String) {
        lock.lock()
        let formatter = DateFormatter()
        formatter.dateFormat = "HH:mm:ss"
        lines.append("\(formatter.string(from: Date())) \(stage)")
        if lines.count > maxLogLines {
            lines.removeFirst(lines.count - maxLogLines)
        }
        let snapshot = lines
        lock.unlock()
        let defaults = UserDefaults.standard
        defaults.set(stage, forKey: stageKey)
        defaults.set(snapshot, forKey: logKey)
    }
}
