using SharpCompress.Common;

namespace SteganographyUnzip;

internal sealed class ConsoleProgressReporter : IProgress<ProgressReport>, IDisposable
{
    private const int BarWidth = 24;
    private const int MaxMessageLength = 42;
    private readonly object _sync = new();
    private readonly bool _enabled = !Console.IsOutputRedirected;
    private string _message = "解压中";
    private int _percent;
    private int _lastLineLength;
    private bool _hasRendered;
    private bool _disposed;

    public void SetStep(string message)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _message = Truncate(message, MaxMessageLength);
            _percent = 0;
            if (_hasRendered)
                Render();
        }
    }

    public void Report(ProgressReport value)
    {
        double? fraction = value.PercentComplete;
        if (fraction == null && value.TotalBytes is > 0)
            fraction = (double)value.BytesTransferred / value.TotalBytes.Value;
        if (fraction == null)
            return;

        lock (_sync)
        {
            if (_disposed)
                return;

            _percent = Math.Clamp((int)Math.Round(fraction.Value * 100), 0, 100);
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
            Console.Write(Environment.NewLine);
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
