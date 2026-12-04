using SharpCompress.Common;

namespace SteganographyUnzip;

internal sealed class ConsoleProgressReporter : IProgress<ProgressReport>, IDisposable
{
    private const int BarWidth = 24;
    private const int MaxMessageLength = 42;
    private readonly object _sync = new();
    private readonly bool _enabled = !Console.IsOutputRedirected;
    private string _message = "解压中";
    private long _totalBytes;
    private long _completedBytes;
    private long _currentEntryBytes;
    private long _currentEntryTotalBytes;
    private string? _currentEntryPath;
    private int _percent;
    private int _lastLineLength;
    private bool _hasRendered;
    private bool _disposed;

    public void SetStep(string message, long totalBytes = 0)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _message = Truncate(message, MaxMessageLength);
            _totalBytes = Math.Max(0, totalBytes);
            _completedBytes = 0;
            _currentEntryBytes = 0;
            _currentEntryTotalBytes = 0;
            _currentEntryPath = null;
            _percent = 0;
            if (_hasRendered)
                Render();
        }
    }

    public void Report(ProgressReport value)
    {
        lock (_sync)
        {
            if (_disposed)
                return;

            if (!string.Equals(_currentEntryPath, value.EntryPath, StringComparison.Ordinal))
            {
                _completedBytes += Math.Max(_currentEntryBytes, _currentEntryTotalBytes);
                _currentEntryBytes = 0;
                _currentEntryTotalBytes = 0;
                _currentEntryPath = value.EntryPath;
            }

            long entryBytes = value.BytesTransferred;
            if (value.TotalBytes is > 0)
            {
                _currentEntryTotalBytes = value.TotalBytes.Value;
                entryBytes = Math.Min(entryBytes, value.TotalBytes.Value);
            }
            _currentEntryBytes = Math.Max(_currentEntryBytes, entryBytes);

            if (_totalBytes > 0)
            {
                long transferred = Math.Min(_totalBytes, _completedBytes + _currentEntryBytes);
                _percent = Math.Clamp((int)(100.0 * transferred / _totalBytes), 0, 99);
            }
            else if (value.PercentComplete is double percent)
            {
                _percent = Math.Clamp((int)Math.Round(percent * 100), 0, 100);
            }

            Render();
        }
    }

    public void CompleteStep()
    {
        lock (_sync)
        {
            if (_disposed)
                return;

            _percent = 100;
            Render();
            if (_enabled)
                Console.WriteLine();
            _hasRendered = false;
            _lastLineLength = 0;
        }
    }

    public void EndLine()
    {
        lock (_sync)
        {
            if (!_enabled || !_hasRendered)
                return;

            Console.WriteLine();
            _hasRendered = false;
            _lastLineLength = 0;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;

            if (_enabled && _hasRendered)
                Console.WriteLine();
            _disposed = true;
        }
    }

    private void Render()
    {
        if (!_enabled)
            return;

        int filled = _percent * BarWidth / 100;
        string bar = new string('#', filled) + new string('-', BarWidth - filled);
        string line = $"{_message} [{bar}] {_percent,3}%";
        int lineLength = Math.Max(_lastLineLength, line.Length);
        Console.Write('\r');
        Console.Write(line.PadRight(lineLength));
        _lastLineLength = lineLength;
        _hasRendered = true;
    }

    private static string Truncate(string value, int maxLength)
    {
        if (value.Length <= maxLength)
            return value;

        return value[..(maxLength - 3)] + "...";
    }
}
