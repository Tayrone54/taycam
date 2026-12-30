namespace TayCam.Core.Diagnostics;

/// <summary>Log local em arquivo com rotação simples (5 arquivos de ~1 MB). Sem telemetria.</summary>
public sealed class FileLogger
{
    private readonly string _directory;
    private readonly object _lock = new();
    private const long MaxBytes = 1024 * 1024;
    private const int MaxFiles = 5;

    public FileLogger(string directory) => _directory = directory;

    public static FileLogger Default() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TayCam", "logs"));

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message, Exception? exception = null) =>
        Write("ERROR", exception is null ? message : $"{message} :: {exception}");

    private void Write(string level, string message)
    {
        try
        {
            lock (_lock)
            {
                Directory.CreateDirectory(_directory);
                var path = Path.Combine(_directory, "taycam.log");
                if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
                    Rotate(path);
                File.AppendAllText(path,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Log nunca derruba o app.
        }
    }

    private void Rotate(string path)
    {
        for (var i = MaxFiles - 1; i >= 1; i--)
        {
            var source = i == 1 ? path : Path.Combine(_directory, $"taycam.{i - 1}.log");
            var target = Path.Combine(_directory, $"taycam.{i}.log");
            if (File.Exists(source))
                File.Move(source, target, overwrite: true);
        }
    }
}
