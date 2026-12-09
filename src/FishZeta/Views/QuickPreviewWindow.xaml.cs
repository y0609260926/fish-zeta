using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using FishZeta.Interop;
using FishZeta.Resources;
using FishZeta.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Windows.Win32;

namespace FishZeta.Views;

public partial class QuickPreviewWindow : Window
{
    private readonly IShellIconService? _iconService;
    private readonly ILogger<QuickPreviewWindow> _logger;
    private CancellationTokenSource? _loadCts;

    public string? CurrentPath { get; private set; }

    public QuickPreviewWindow(IShellIconService? iconService = null, ILogger<QuickPreviewWindow>? logger = null)
    {
        _iconService = iconService;
        _logger = logger ?? NullLogger<QuickPreviewWindow>.Instance;
        InitializeComponent();
        PositionOnCursorMonitor();
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        DesktopHostHelper.ApplyFluentDialogBackdrop(this);
        DesktopHostHelper.SetToolWindowStyle(this);
    }

    private void PositionOnCursorMonitor()
    {
        var (sx, sy) = MonitorHelper.GetPrimaryMonitorDpiScale();
        RectBox workArea;
        if (PInvoke.GetCursorPos(out var pt))
        {
            (_, workArea) = MonitorHelper.GetMonitorBoundsAndWorkAreaInWindowDips(pt.X, pt.Y, sx, sy);
        }
        else
        {
            var wa = SystemParameters.WorkArea;
            workArea = new RectBox(wa.X, wa.Y, wa.Width, wa.Height);
        }

        var targetW = Math.Min(Width, Math.Max(MinWidth, workArea.Width - 64));
        var targetH = Math.Min(Height, Math.Max(MinHeight, workArea.Height - 64));
        Width = targetW;
        Height = targetH;
        Left = workArea.X + (workArea.Width - targetW) / 2.0;
        Top = workArea.Y + (workArea.Height - targetH) / 2.0;
    }

    public void ShowFile(string fullPath)
    {
        CurrentPath = fullPath;
        FileNameText.Text = Path.GetFileName(fullPath);
        if (string.IsNullOrWhiteSpace(FileNameText.Text))
            FileNameText.Text = fullPath;

        var ext = Path.GetExtension(fullPath);
        KindBadgeText.Text = Directory.Exists(fullPath)
            ? "DIR"
            : (string.IsNullOrEmpty(ext) ? "FILE" : ext.TrimStart('.').ToUpperInvariant());

        MetadataText.Text = fullPath;
        LoadingText.Visibility = Visibility.Visible;
        ImagePreviewHost.Visibility = Visibility.Collapsed;
        TextPreviewHost.Visibility = Visibility.Collapsed;
        SummaryPreviewHost.Visibility = Visibility.Collapsed;

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _loadCts = cts;

        LoadPayloadAsync(fullPath, cts.Token).SafeFireAndForget(_logger, "QuickPreviewLoad");
    }

    private async Task LoadPayloadAsync(string fullPath, CancellationToken token)
    {
        try
        {
            var payload = await QuickPreviewService.LoadPreviewAsync(fullPath, _iconService, token);
            if (token.IsCancellationRequested || !IsLoaded)
                return;

            ApplyPayload(payload);
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer file selection or window closed
        }
        catch (Exception ex)
        {
            LogMessages.LogFileOperationFailed(_logger, ex, "QuickPreviewLoad", fullPath);
        }
    }

    private void ApplyPayload(QuickPreviewPayload payload)
    {
        LoadingText.Visibility = Visibility.Collapsed;
        var meta = payload.Metadata;

        var metaParts = new List<string>();
        if (meta.Kind == QuickPreviewKind.Directory && meta.DirectoryItemCount is int count)
        {
            metaParts.Add(string.Format(Strings.QuickPreview_DirectoryCountFormat, count));
        }
        else if (meta.SizeBytes is long size)
        {
            metaParts.Add(QuickPreviewService.FormatFileSize(size));
        }

        if (meta.LastWriteTimeUtc is DateTime utc)
            metaParts.Add(utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));

        MetadataText.Text = metaParts.Count > 0 ? string.Join(" · ", metaParts) : meta.FullPath;

        if (!string.IsNullOrWhiteSpace(payload.ErrorMessage))
        {
            SummaryImage.Source = null;
            SummaryMessageText.Text = payload.ErrorMessage;
            SummaryPathText.Text = meta.FullPath;
            SummaryPreviewHost.Visibility = Visibility.Visible;
            return;
        }

        if (meta.Kind == QuickPreviewKind.Image && payload.Image is not null)
        {
            PreviewImage.Source = payload.Image;
            ImagePreviewHost.Visibility = Visibility.Visible;
            return;
        }

        if ((meta.Kind == QuickPreviewKind.TextCode || meta.Kind == QuickPreviewKind.Directory) &&
            payload.TextContent is not null)
        {
            PreviewTextBox.Text = payload.TextContent;
            PreviewTextBox.ScrollToHome();
            TruncatedBanner.Visibility = payload.TextTruncated && meta.Kind == QuickPreviewKind.TextCode
                ? Visibility.Visible
                : Visibility.Collapsed;
            TextPreviewHost.Visibility = Visibility.Visible;
            return;
        }

        SummaryImage.Source = payload.Image;
        SummaryMessageText.Text = meta.Kind == QuickPreviewKind.Pdf
            ? Strings.QuickPreview_PdfNotice
            : Strings.QuickPreview_Unsupported;
        SummaryPathText.Text = meta.FullPath;
        SummaryPreviewHost.Visibility = Visibility.Visible;
    }

    private void OpenDefaultButton_Click(object sender, RoutedEventArgs e) => OpenDefaultAndClose();

    private void OpenLocationButton_Click(object sender, RoutedEventArgs e) => OpenLocation();

    private void CopyPathButton_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(CurrentPath))
        {
            try
            {
                System.Windows.Clipboard.SetText(CurrentPath);
            }
            catch
            {
                // Ignore clipboard contention
            }
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void OpenDefaultAndClose()
    {
        if (string.IsNullOrWhiteSpace(CurrentPath))
            return;

        try
        {
            using var proc = Process.Start(new ProcessStartInfo { FileName = CurrentPath, UseShellExecute = true });
            Close();
        }
        catch (Exception ex)
        {
            LogMessages.LogFileOperationFailed(_logger, ex, "QuickPreviewOpenDefault", CurrentPath);
        }
    }

    private void OpenLocation()
    {
        if (string.IsNullOrWhiteSpace(CurrentPath))
            return;

        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{CurrentPath}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            LogMessages.LogFileOperationFailed(_logger, ex, "QuickPreviewOpenLocation", CurrentPath);
        }
    }

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape || (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None))
        {
            Close();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
                OpenLocation();
            else
                OpenDefaultAndClose();
            e.Handled = true;
        }
        else if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (PreviewTextBox.Visibility == Visibility.Visible && PreviewTextBox.SelectionLength > 0)
                return;
            CopyPathButton_Click(sender, e);
            e.Handled = true;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        base.OnClosed(e);
    }
}
