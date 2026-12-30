using System.Media;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using FishZeta.Interop;
using FishZeta.Resources;
using WpfButton = System.Windows.Controls.Button;

namespace FishZeta.Views;

public sealed record FluentDialogAction(
    string Id,
    string Text,
    bool IsPrimary = false,
    bool IsDanger = false,
    bool IsDefault = false,
    bool IsCancel = false,
    bool CloseOnClick = true,
    Action? OnClick = null);

public partial class FluentMessageBox : Window
{
    internal const double CompactWidth = 380.0;
    internal const double StandardWidth = 430.0;
    internal const double WideWidth = 520.0;

    private readonly MessageBoxImage _icon;
    private readonly MessageBoxResult _dismissResult;
    private WpfButton? _initialFocusButton;

    public MessageBoxResult Result { get; private set; } = MessageBoxResult.None;
    public string? SelectedActionId { get; private set; }

    internal readonly record struct IconVisualSpec(
        bool Visible,
        string Glyph,
        string AccentResourceKey,
        string OnAccentResourceKey);

    internal readonly record struct ButtonVisualSpec(
        string Text,
        MessageBoxResult Result,
        string StyleResourceKey,
        bool IsDefault,
        bool IsCancel);

    private FluentMessageBox(string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon)
    {
        InitializeComponent();

        _icon = icon;
        _dismissResult = ResolveDismissResult(button);

        Width = ResolveDialogWidth(messageBoxText);
        Title = caption;
        CaptionTextBlock.Text = caption;
        MessageTextBlock.Text = messageBoxText;

        ApplySemanticChrome(icon);
        BuildButtons(button, icon);
    }

    private FluentMessageBox(string messageBoxText, string caption, MessageBoxImage icon, IReadOnlyList<FluentDialogAction> actions)
    {
        InitializeComponent();

        _icon = icon;
        _dismissResult = MessageBoxResult.None;

        Width = ResolveDialogWidth(messageBoxText);
        Title = caption;
        CaptionTextBlock.Text = caption;
        MessageTextBlock.Text = messageBoxText;

        ApplySemanticChrome(icon);
        BuildCustomButtons(actions);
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
            dialog.Topmost = owner.Topmost;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dialog.Topmost = true;
        }

        dialog.ShowDialog();
        return dialog.Result == MessageBoxResult.None ? dialog._dismissResult : dialog.Result;
    }

    public static string? ShowActions(
        string messageBoxText,
        string? caption,
        MessageBoxImage icon,
        IReadOnlyList<FluentDialogAction> actions,
        Window? owner = null,
        bool showInTaskbar = false)
    {
        var resolvedCaption = string.IsNullOrWhiteSpace(caption) ? Strings.App_Name : caption;
        var dialog = new FluentMessageBox(messageBoxText, resolvedCaption, icon, actions)
        {
            ShowInTaskbar = showInTaskbar
        };

        if (owner is { IsLoaded: true, IsVisible: true })
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            dialog.Topmost = owner.Topmost;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dialog.Topmost = true;
        }

        dialog.ShowDialog();
        return dialog.SelectedActionId;
    }

    internal static double ResolveDialogWidth(string? messageBoxText)
    {
        if (string.IsNullOrEmpty(messageBoxText))
            return CompactWidth;

        var lineCount = 1;
        for (var i = 0; i < messageBoxText.Length; i++)
        {
            if (messageBoxText[i] == '\n')
                lineCount++;
        }

        if (lineCount > 5 || messageBoxText.Length > 140)
            return WideWidth;

        if (lineCount <= 2 && messageBoxText.Length <= 48)
            return CompactWidth;

        return StandardWidth;
    }

    internal static IconVisualSpec ResolveIconSpec(MessageBoxImage icon) => icon switch
    {
        MessageBoxImage.Information => new IconVisualSpec(
            Visible: true,
            Glyph: "\uE946",
            AccentResourceKey: "AccentBrush",
            OnAccentResourceKey: "AccentOnColorTextBrush"),

        MessageBoxImage.Question => new IconVisualSpec(
            Visible: true,
            Glyph: "\uE897",
            AccentResourceKey: "StatusQuestionAccentBrush",
            OnAccentResourceKey: "StatusQuestionOnAccentBrush"),

        MessageBoxImage.Warning => new IconVisualSpec(
            Visible: true,
            Glyph: "\uE7BA",
            AccentResourceKey: "StatusWarningAccentBrush",
            OnAccentResourceKey: "StatusWarningOnAccentBrush"),

        MessageBoxImage.Error => new IconVisualSpec(
            Visible: true,
            Glyph: "\uEA39",
            AccentResourceKey: "StatusDangerAccentBrush",
            OnAccentResourceKey: "StatusDangerOnAccentBrush"),

        _ => new IconVisualSpec(
            Visible: false,
            Glyph: string.Empty,
            AccentResourceKey: string.Empty,
            OnAccentResourceKey: string.Empty)
    };

    internal static IReadOnlyList<ButtonVisualSpec> ResolveButtonSpecs(MessageBoxButton button, MessageBoxImage icon)
    {
        var isDestructive = icon is MessageBoxImage.Warning or MessageBoxImage.Error;
        var confirmStyle = isDestructive ? "FluentDangerButtonStyle" : "FluentPrimaryButtonStyle";

        return button switch
        {
            MessageBoxButton.OKCancel =>
            [
                new ButtonVisualSpec(Strings.Common_Cancel, MessageBoxResult.Cancel, "FluentSecondaryButtonStyle", IsDefault: isDestructive, IsCancel: true),
                new ButtonVisualSpec(Strings.Common_Ok, MessageBoxResult.OK, confirmStyle, IsDefault: !isDestructive, IsCancel: false)
            ],
            MessageBoxButton.YesNo =>
            [
                new ButtonVisualSpec(Strings.Common_No, MessageBoxResult.No, "FluentSecondaryButtonStyle", IsDefault: isDestructive, IsCancel: true),
                new ButtonVisualSpec(Strings.Common_Yes, MessageBoxResult.Yes, confirmStyle, IsDefault: !isDestructive, IsCancel: false)
            ],
            MessageBoxButton.YesNoCancel =>
            [
                new ButtonVisualSpec(Strings.Common_Cancel, MessageBoxResult.Cancel, "FluentSecondaryButtonStyle", IsDefault: isDestructive, IsCancel: true),
                new ButtonVisualSpec(Strings.Common_No, MessageBoxResult.No, "FluentSecondaryButtonStyle", IsDefault: false, IsCancel: false),
                new ButtonVisualSpec(Strings.Common_Yes, MessageBoxResult.Yes, confirmStyle, IsDefault: !isDestructive, IsCancel: false)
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

    private void ApplySemanticChrome(MessageBoxImage icon)
    {
        IconVectorInfo.Visibility = Visibility.Collapsed;
        IconVectorQuestion.Visibility = Visibility.Collapsed;
        IconVectorWarning.Visibility = Visibility.Collapsed;
        IconVectorError.Visibility = Visibility.Collapsed;

        var spec = ResolveIconSpec(icon);
        if (!spec.Visible)
        {
            IconHost.Visibility = Visibility.Collapsed;
            return;
        }

        IconHost.Visibility = Visibility.Visible;
        IconBadge.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, spec.AccentResourceKey);
        IconBadge.SetResourceReference(TextElement.ForegroundProperty, spec.OnAccentResourceKey);

        var activeVector = icon switch
        {
            MessageBoxImage.Information => (UIElement)IconVectorInfo,
            MessageBoxImage.Question => IconVectorQuestion,
            MessageBoxImage.Warning => IconVectorWarning,
            MessageBoxImage.Error => IconVectorError,
            _ => null
        };

        if (activeVector is not null)
            activeVector.Visibility = Visibility.Visible;
    }

    private void BuildButtons(MessageBoxButton button, MessageBoxImage icon)
    {
        ButtonsGrid.Children.Clear();
        _initialFocusButton = null;

        var specs = ResolveButtonSpecs(button, icon);
        if (specs.Count == 1)
        {
            ButtonsGrid.Columns = 1;
            ButtonsGrid.HorizontalAlignment = System.Windows.HorizontalAlignment.Right;
            ButtonsGrid.Margin = new Thickness(0);
        }
        else
        {
            ButtonsGrid.Columns = specs.Count;
            ButtonsGrid.HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch;
            ButtonsGrid.Margin = new Thickness(-4, 0, -4, 0);
        }

        for (var i = 0; i < specs.Count; i++)
        {
            var spec = specs[i];
            var btn = new WpfButton
            {
                Content = spec.Text,
                MinWidth = specs.Count == 1 ? 112 : 0,
                MinHeight = 34,
                IsDefault = spec.IsDefault,
                IsCancel = spec.IsCancel,
                Margin = specs.Count == 1 ? new Thickness(0) : new Thickness(4, 0, 4, 0)
            };

            btn.SetResourceReference(StyleProperty, spec.StyleResourceKey);
            btn.Click += (_, _) =>
            {
                Result = spec.Result;
                Close();
            };

            if (spec.IsDefault)
                _initialFocusButton = btn;

            ButtonsGrid.Children.Add(btn);
        }
    }

    internal static IReadOnlyList<ButtonVisualSpec> ResolveCustomButtonSpecs(IReadOnlyList<FluentDialogAction> actions)
    {
        var list = new List<ButtonVisualSpec>(actions.Count);
        for (var i = 0; i < actions.Count; i++)
        {
            var action = actions[i];
            var styleKey = action.IsDanger
                ? "FluentDangerButtonStyle"
                : action.IsPrimary
                    ? "FluentPrimaryButtonStyle"
                    : "FluentSecondaryButtonStyle";

            list.Add(new ButtonVisualSpec(
                action.Text,
                MessageBoxResult.None,
                styleKey,
                action.IsDefault,
                action.IsCancel));
        }
        return list;
    }

    private void BuildCustomButtons(IReadOnlyList<FluentDialogAction> actions)
    {
        ButtonsGrid.Children.Clear();
        _initialFocusButton = null;

        var specs = ResolveCustomButtonSpecs(actions);
        if (specs.Count == 1)
        {
            ButtonsGrid.Columns = 1;
            ButtonsGrid.HorizontalAlignment = System.Windows.HorizontalAlignment.Right;
            ButtonsGrid.Margin = new Thickness(0);
        }
        else
        {
            ButtonsGrid.Columns = Math.Max(1, specs.Count);
            ButtonsGrid.HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch;
            ButtonsGrid.Margin = new Thickness(-4, 0, -4, 0);
        }

        for (var i = 0; i < actions.Count; i++)
        {
            var action = actions[i];
            var spec = specs[i];
            var btn = new WpfButton
            {
                Content = spec.Text,
                MinWidth = specs.Count == 1 ? 112 : 0,
                MinHeight = 34,
                IsDefault = spec.IsDefault,
                IsCancel = spec.IsCancel,
                Margin = specs.Count == 1 ? new Thickness(0) : new Thickness(4, 0, 4, 0)
            };

            btn.SetResourceReference(StyleProperty, spec.StyleResourceKey);
            btn.Click += (_, _) =>
            {
                action.OnClick?.Invoke();
                if (action.CloseOnClick)
                {
                    SelectedActionId = action.Id;
                    Close();
                }
            };

            if (spec.IsDefault)
                _initialFocusButton = btn;

            ButtonsGrid.Children.Add(btn);
        }
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
        => DesktopHostHelper.ApplyFluentDialogBackdrop(this);

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        Activate();
        _initialFocusButton?.Focus();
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
