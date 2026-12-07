using System.Windows.Interop;

namespace FishZeta.Interop;

/// <summary>
/// Lightweight 0x0 message-only <see cref="HwndSource"/> sink shared by Win32 notification listeners.
/// </summary>
internal sealed class HwndMessageSink : IDisposable
{
    private static readonly IntPtr HwndMessage = new(-3);

    private readonly HwndSourceHook _hook;
    private HwndSource? _hwndSource;
    private bool _disposed;

    public IntPtr Handle => _hwndSource?.Handle ?? IntPtr.Zero;

    public HwndMessageSink(string windowName, HwndSourceHook hook)
    {
        _hook = hook;
        var parameters = new HwndSourceParameters(windowName)
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ParentWindow = HwndMessage
        };

        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(_hook);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(_hook);
            _hwndSource.Dispose();
            _hwndSource = null;
        }
    }
}
