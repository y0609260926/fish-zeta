using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace FishZeta.Views;

/// <summary>
/// Captures a synchronous bitmap snapshot of visible windows before a theme switch,
/// overlays the snapshot via an Adorner while the new theme renders once underneath,
/// and cross-fades the old frame out without per-frame style re-interpolation.
/// </summary>
internal static class ThemeCrossFade
{
    private const int MaxCapturePixels = 4096;
    private static readonly CubicEase FadeEase = CreateEase();

    private static CubicEase CreateEase()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    public static Session CaptureVisibleWindows(System.Windows.Application app)
    {
        if (!SystemParameters.ClientAreaAnimation)
            return Session.Empty;

        var entries = new List<CapturedEntry>();
        foreach (Window win in app.Windows)
        {
            if (!win.IsVisible || !win.IsLoaded || win.WindowState == WindowState.Minimized)
                continue;

            // Skip full-virtual-screen transparent desktop canvas and startup splash
            if (win is DesktopCanvasWindow or StartupSplashWindow)
                continue;

            if (win.Content is not FrameworkElement content)
                continue;

            var width = content.ActualWidth;
            var height = content.ActualHeight;
            if (width <= 1 || height <= 1)
                continue;

            var adornerLayer = AdornerLayer.GetAdornerLayer(content);
            if (adornerLayer is null)
                continue;

            try
            {
                var dpi = VisualTreeHelper.GetDpi(content);
                var pixelW = Math.Clamp((int)Math.Ceiling(width * dpi.DpiScaleX), 1, MaxCapturePixels);
                var pixelH = Math.Clamp((int)Math.Ceiling(height * dpi.DpiScaleY), 1, MaxCapturePixels);

                var bitmap = new RenderTargetBitmap(pixelW, pixelH, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
                bitmap.Render(content);
                bitmap.Freeze();

                // Remove any prior cross-fade adorner after capturing so overlapping fades stay continuous
                RemoveExistingAdorners(adornerLayer, content);

                var adorner = new SnapshotAdorner(content, bitmap, new System.Windows.Size(width, height));
                adornerLayer.Add(adorner);
                entries.Add(new CapturedEntry(win, adornerLayer, adorner));
            }
            catch
            {
                // Ignore capture failures on transient/closing windows
            }
        }

        return entries.Count == 0 ? Session.Empty : new Session(entries);
    }

    private static void RemoveExistingAdorners(AdornerLayer layer, UIElement adorned)
    {
        var existing = layer.GetAdorners(adorned);
        if (existing is null)
            return;

        foreach (var item in existing)
        {
            if (item is SnapshotAdorner)
                layer.Remove(item);
        }
    }

    internal readonly record struct CapturedEntry(Window Window, AdornerLayer Layer, SnapshotAdorner Adorner);

    public sealed class Session
    {
        public static readonly Session Empty = new([]);

        private readonly List<CapturedEntry> _entries;
        private bool _started;

        internal Session(List<CapturedEntry> entries)
        {
            _entries = entries;
        }

        public void PlayAndRelease(int durationMs = 200)
        {
            if (_started || _entries.Count == 0)
                return;

            _started = true;

            // Wait one composition frame so the new theme paints underneath before fading out the snapshot.
            EventHandler? onRender = null;
            onRender = (_, _) =>
            {
                CompositionTarget.Rendering -= onRender;
                StartFade(durationMs);
            };
            CompositionTarget.Rendering += onRender;
        }

        private void StartFade(int durationMs)
        {
            var duration = TimeSpan.FromMilliseconds(durationMs);
            foreach (var entry in _entries)
            {
                if (!entry.Window.IsLoaded || !entry.Window.IsVisible)
                {
                    SafeRemove(entry);
                    continue;
                }

                var localEntry = entry;
                EventHandler? onClosed = null;
                onClosed = (_, _) =>
                {
                    localEntry.Window.Closed -= onClosed;
                    SafeRemove(localEntry);
                };
                localEntry.Window.Closed += onClosed;

                var fade = new DoubleAnimation(1.0, 0.0, duration)
                {
                    EasingFunction = FadeEase
                };
                fade.Completed += (_, _) =>
                {
                    localEntry.Window.Closed -= onClosed;
                    SafeRemove(localEntry);
                };
                localEntry.Adorner.BeginAnimation(UIElement.OpacityProperty, fade);
            }
        }

        private static void SafeRemove(CapturedEntry entry)
        {
            try
            {
                entry.Adorner.BeginAnimation(UIElement.OpacityProperty, null);
                entry.Layer.Remove(entry.Adorner);
            }
            catch
            {
                // Window or layer already torn down
            }
        }
    }

    internal sealed class SnapshotAdorner : Adorner
    {
        private readonly ImageSource _snapshot;
        private readonly System.Windows.Size _renderSize;

        public SnapshotAdorner(UIElement adornedElement, ImageSource snapshot, System.Windows.Size renderSize)
            : base(adornedElement)
        {
            _snapshot = snapshot;
            _renderSize = renderSize;
            IsHitTestVisible = false;
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            drawingContext.DrawImage(_snapshot, new Rect(new System.Windows.Point(0, 0), _renderSize));
        }
    }
}
