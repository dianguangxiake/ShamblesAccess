using System.Text;

namespace ShamblesAccess.Worker;

internal sealed class WorkerLogger : IDisposable
{
    private readonly object _lock = new();
    private readonly StreamWriter? _fileWriter;

    public WorkerLogger(string logPath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(logPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var stream = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            _fileWriter = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch
        {
            _fileWriter = null;
        }
    }

    public void Info(string message) => Write("INFO", message);
    public void Warning(string message) => Write("WARNING", message);
    public void Error(string message) => Write("ERROR", message);

    private void Write(string level, string message)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss,fff} [{level}] {message}";
        lock (_lock)
        {
            try { _fileWriter?.WriteLine(line); } catch { }
            try { Console.Out.WriteLine(line); } catch { }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            try { _fileWriter?.Flush(); } catch { }
            try { _fileWriter?.Dispose(); } catch { }
        }
    }
}

