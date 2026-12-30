using System.IO.Pipes;
using System.Text;

namespace LanguageCursor.Services;

public enum KeyboardBacklightStatus { Off, NotFound, Unsupported, Connected }

/// <summary>
/// Shows a colour on the keyboard backlight through OmenMon, which owns the hardware access.
/// The colour lasts as long as the pipe is open: closing it (pause, exit, crash) brings back the user's own colour.
/// </summary>
public sealed class KeyboardBacklightService : IDisposable
{
    private const string PipeName = "OmenMon.KeyboardBacklight";
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(10);

    private readonly AppLogger _logger;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0);
    private volatile string? _wanted;
    private volatile bool _started;

    public KeyboardBacklightService(AppLogger logger) => _logger = logger;

    /// <summary>Raised on a background thread.</summary>
    public event Action<KeyboardBacklightStatus>? StatusChanged;
    public KeyboardBacklightStatus Status { get; private set; }

    /// <param name="color">RRGGBB, or null to release the keyboard.</param>
    public void SetColor(string? color)
    {
        if (color == _wanted) return;
        _wanted = color;
        _wake.Release();
        if (_started) return;
        _started = true;
        _ = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        NamedPipeClientStream? pipe = null;
        Task<int>? closed = null;
        string? sent = null;

        void Close()
        {
            pipe?.Dispose();
            pipe = null;
            closed = null;
            sent = null;
        }

        try
        {
            while (true)
            {
                var wanted = _wanted;
                try
                {
                    // OmenMon sends nothing after its greeting, so a finished read means it closed the pipe.
                    if (wanted is null || closed is { IsCompleted: true }) Close();
                    if (wanted is null) SetStatus(KeyboardBacklightStatus.Off);
                    else
                    {
                        if (pipe is null)
                        {
                            pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                            pipe.Connect(0);
                            if (await ReadGreetingAsync(pipe) == "ready")
                            {
                                closed = pipe.ReadAsync(new byte[1], 0, 1);
                                SetStatus(KeyboardBacklightStatus.Connected);
                            }
                            else
                            {
                                Close();
                                SetStatus(KeyboardBacklightStatus.Unsupported);
                            }
                        }
                        if (pipe is not null && sent != wanted)
                        {
                            await pipe.WriteAsync(Encoding.ASCII.GetBytes(wanted + "\n"), _stop.Token);
                            sent = wanted;
                        }
                    }
                }
                catch (Exception ex) when (!_stop.IsCancellationRequested)
                {
                    // Usually OmenMon isn't running (yet), or it has just been closed.
                    if (ex is not (TimeoutException or IOException)) _logger.Error("Keyboard backlight connection failed", ex);
                    Close();
                    SetStatus(KeyboardBacklightStatus.NotFound);
                }
                await _wake.WaitAsync(wanted is null ? Timeout.InfiniteTimeSpan : CheckInterval, _stop.Token);
            }
        }
        catch (OperationCanceledException) { /* The app is exiting. */ }
        finally { Close(); }
    }

    private async Task<string> ReadGreetingAsync(NamedPipeClientStream pipe)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        timeout.CancelAfter(ReplyTimeout);
        var text = "";
        var buffer = new byte[32];
        while (!text.Contains('\n') && text.Length < buffer.Length)
        {
            var count = await pipe.ReadAsync(buffer, timeout.Token);
            if (count == 0) throw new EndOfStreamException();
            text += Encoding.ASCII.GetString(buffer, 0, count);
        }
        return text.Trim();
    }

    private void SetStatus(KeyboardBacklightStatus status)
    {
        if (Status == status) return;
        Status = status;
        _logger.Info($"Keyboard backlight: {status}");
        StatusChanged?.Invoke(status);
    }

    public void Dispose() => _stop.Cancel();
}
