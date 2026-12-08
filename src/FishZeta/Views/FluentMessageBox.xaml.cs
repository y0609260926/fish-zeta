using System.Media;
using System.Windows;
using System.Windows.Input;
using FishZeta.Interop;
using FishZeta.Resources;
using WpfButton = System.Windows.Controls.Button;

namespace FishZeta.Views;

public partial class FluentMessageBox : Window
{
    private readonly MessageBoxImage _icon;
    private readonly MessageBoxResult _dismissResult;
    private readonly string _caption;
    private readonly string _message;

    public MessageBoxResult Result { get; private set; } = MessageBoxResult.None;

    internal readonly record struct IconVisualSpec(
        bool Visible,
        string Glyph,
        string BackgroundResourceKey,
        string BorderResourceKey,
        string ForegroundResourceKey);

    internal readonly record struct ButtonVisualSpec(
        string Text,
        MessageBoxResult Result,
        string StyleResourceKey,
        bool IsDefault,
        bool IsCancel);

    private FluentMessageBox(string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon)
    {
        InitializeComponent();

        _caption = caption;
        _message = messageBoxText;
        _icon = icon;
        _dismissResult = ResolveDismissResult(button);

        Title = caption;
        CaptionTextBlock.Text = caption;
        MessageTextBlock.Text = messageBoxText;

        ApplyIcon(icon);
        BuildButtons(button, icon);
    }

    public static MessageBoxResult Show(
        string messageBoxText,
        string? caption = null,
        MessageBoxButton button = MessageBoxButton.OK,
        MessageBoxImage icon = MessageBoxImage.None)
        => Show(owner: null, messageBoxText, caption, button, icon);

    public static MessageBoxResult Show(
        Window? owner,
        string messageBoxText,
        string? caption = null,
        MessageBoxButton button = MessageBoxButton.OK,
        MessageBoxImage icon = MessageBoxImage.None)
    {
        var resolvedCaption = string.IsNullOrWhiteSpace(caption) ? Strings.App_Name : caption;
        var dialog = new FluentMessageBox(messageBoxText, resolvedCaption, button, icon);

        if (owner is { IsLoaded: true, IsVisible: true })
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dialog.Topmost = true;
        }

        dialog.ShowDialog();
        return dialog.Result == MessageBoxResult.None ? dialog._dismissResult : dialog.Result;
    }

    internal static IconVisualSpec ResolveIconSpec(MessageBoxImage icon) => icon switch
    {
        MessageBoxImage.Information => new IconVisualSpec(
            Visible: true,
            Glyph: "\uE946",
            BackgroundResourceKey: "AccentSubtleFillBrush",
            BorderResourceKey: "AccentSubtleBorderBrush",
            ForegroundResourceKey: "AccentTextBrush"),

        MessageBoxImage.Question => new IconVisualSpec(
            Visible: true,
            Glyph: "\uE897",
            BackgroundResourceKey: "AccentSubtleFillBrush",
            BorderResourceKey: "AccentSubtleBorderBrush",
            ForegroundResourceKey: "AccentTextBrush"),

        MessageBoxImage.Warning => new IconVisualSpec(
            Visible: true,
            Glyph: "\uE7BA",
            BackgroundResourceKey: "StatusWarningBgBrush",
            BorderResourceKey: "StatusWarningBorderBrush",
            ForegroundResourceKey: "StatusWarningFgBrush"),

        MessageBoxImage.Error => new IconVisualSpec(
            Visible: true,
            Glyph: "\uEA39",
            BackgroundResourceKey: "StatusDangerBgBrush",
            BorderResourceKey: "StatusDangerBorderBrush",
            ForegroundResourceKey: "StatusDangerFgBrush"),

        _ => new IconVisualSpec(
            Visible: false,
            Glyph: string.Empty,
            BackgroundResourceKey: string.Empty,
            BorderResourceKey: string.Empty,
            ForegroundResourceKey: string.Empty)
    };

    internal static IReadOnlyList<ButtonVisualSpec> ResolveButtonSpecs(MessageBoxButton button, MessageBoxImage icon)
    {
        var confirmStyle = icon is MessageBoxImage.Warning or MessageBoxImage.Error
            ? "FluentDangerButtonStyle"
            : "FluentPrimaryButtonStyle";

        return button switch
        {
            MessageBoxButton.OKCancel =>
            [
                new ButtonVisualSpec(Strings.Common_Cancel, MessageBoxResult.Cancel, "FluentSecondaryButtonStyle", IsDefault: false, IsCancel: true),
                new ButtonVisualSpec(Strings.Common_Ok, MessageBoxResult.OK, confirmStyle, IsDefault: true, IsCancel: false)
            ],
            MessageBoxButton.YesNo =>
            [
                new ButtonVisualSpec(Strings.Common_No, MessageBoxResult.No, "FluentSecondaryButtonStyle", IsDefault: false, IsCancel: true),
                new ButtonVisualSpec(Strings.Common_Yes, MessageBoxResult.Yes, confirmStyle, IsDefault: true, IsCancel: false)
            ],
            MessageBoxButton.YesNoCancel =>
            [
                new ButtonVisualSpec(Strings.Common_Cancel, MessageBoxResult.Cancel, "FluentSecondaryButtonStyle", IsDefault: false, IsCancel: true),
                new ButtonVisualSpec(Strings.Common_No, MessageBoxResult.No, "FluentSecondaryButtonStyle", IsDefault: false, IsCancel: false),
                new ButtonVisualSpec(Strings.Common_Yes, MessageBoxResult.Yes, confirmStyle, IsDefault: true, IsCancel: false)
            ],
            _ =>
            [
                new ButtonVisualSpec(Strings.Common_Ok, MessageBoxResult.OK, "FluentPrimaryButtonStyle", IsDefault: true, IsCancel: true)
            ]
        };
    }

    internal static MessageBoxResult ResolveDismissResult(MessageBoxButton button) => button switch
    {
        MessageBoxButton.OKCancel => MessageBoxResult.Cancel,
        MessageBoxButton.YesNoCancel => MessageBoxResult.Cancel,
        MessageBoxButton.YesNo => MessageBoxResult.No,
        _ => MessageBoxResult.OK
    };

    private void ApplyIcon(MessageBoxImage icon)
    {
        var spec = ResolveIconSpec(icon);
        if (!spec.Visible)
        {
            IconBadge.Visibility = Visibility.Collapsed;
            return;
        }

        IconBadge.Visibility = Visibility.Visible;
        IconGlyph.Text = spec.Glyph;
        IconBadge.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, spec.BackgroundResourceKey);
        IconBadge.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, spec.BorderResourceKey);
        IconGlyph.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, spec.ForegroundResourceKey);
    }

    private void BuildButtons(MessageBoxButton button, MessageBoxImage icon)
    {
        ButtonsPanel.Children.Clear();
        var specs = ResolveButtonSpecs(button, icon);

        for (var i = 0; i < specs.Count; i++)
        {
            var spec = specs[i];
            var btn = new WpfButton
            {
                Content = spec.Text,
                MinWidth = 82,
                IsDefault = spec.IsDefault,
                IsCancel = spec.IsCancel,
                Margin = i == 0 ? new Thickness(0) : new Thickness(8, 0, 0, 0)
            };

            btn.SetResourceReference(StyleProperty, spec.StyleResourceKey);
            btn.Click += (_, _) =>
            {
                Result = spec.Result;
                Close();
            };

            ButtonsPanel.Children.Add(btn);
        }
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
        => DesktopHostHelper.ApplyFluentDialogBackdrop(this);

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        FluentMotion.RunEntranceDeferred(ContentRoot, fromOpacity: 0.0, offsetX: 0, offsetY: 6, durationMs: 160);
        PlaySystemSound(_icon);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Result = _dismissResult;
        Close();
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Result = _dismissResult;
            Close();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            try
            {
                var copyText = string.IsNullOrEmpty(_caption)
                    ? _message
                    : $"{_caption}{Environment.NewLine}{Environment.NewLine}{_message}";
                System.Windows.Clipboard.SetText(copyText);
                e.Handled = true;
            }
            catch
            {
                // Ignore transient clipboard lock contention
            }
        }
    }

    private static void PlaySystemSound(MessageBoxImage icon)
    {
        try
        {
            switch (icon)
            {
                case MessageBoxImage.Error:
                    SystemSounds.Hand.Play();
                    break;
                case MessageBoxImage.Warning:
                    SystemSounds.Exclamation.Play();
                    break;
                case MessageBoxImage.Information:
                    SystemSounds.Asterisk.Play();
                    break;
                case MessageBoxImage.Question:
                    SystemSounds.Question.Play();
                    break;
            }
        }
        catch
        {
            // Ignore audio device errors
        }
    }
}
