using System.Media;
using CommunityToolkit.Mvvm.Messaging;
using FishZeta.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Toolkit.Uwp.Notifications;

namespace FishZeta.Services;

public interface IToastNotificationService : IDisposable
{
    void Start();
    bool TryShow(TrayNotificationMessage message);
}

public sealed class ToastNotificationService : IToastNotificationService
{
    private readonly IMessenger _messenger;
    private readonly ILogger<ToastNotificationService> _logger;
    private bool _started;
    private bool _disposed;

    [ActivatorUtilitiesConstructor]
    public ToastNotificationService(IMessenger? messenger = null, ILogger<ToastNotificationService>? logger = null)
    {
        _messenger = messenger ?? WeakReferenceMessenger.Default;
        _logger = logger ?? NullLogger<ToastNotificationService>.Instance;
    }

    public void Start()
    {
        if (_disposed || _started)
            return;

        try
        {
            ToastNotificationManagerCompat.OnActivated += OnToastActivated;
            _started = true;
        }
        catch (Exception ex)
        {
            LogMessages.LogToastFallback(_logger, ex.Message);
        }
    }

    public bool TryShow(TrayNotificationMessage message)
    {
        if (_disposed)
            return false;

        try
        {
            var builder = new ToastContentBuilder()
                .AddText(message.Title)
                .AddText(message.Message);

            if (!string.IsNullOrWhiteSpace(message.ActionId) && !string.IsNullOrWhiteSpace(message.ActionLabel))
            {
                var button = new ToastButton()
                    .SetContent(message.ActionLabel)
                    .AddArgument("action", message.ActionId);

                if (!string.IsNullOrWhiteSpace(message.ActionArg))
                    button.AddArgument("arg", message.ActionArg);

                builder.AddButton(button);
            }

            if (message.IsError)
                builder.AddAudio(new ToastAudio { Silent = true });

            builder.Show();

            if (message.IsError)
            {
                try { SystemSounds.Hand.Play(); } catch { }
            }

            return true;
        }
        catch (Exception ex)
        {
            LogMessages.LogToastFallback(_logger, ex.Message);
            return false;
        }
    }

    public static (string? ActionId, string? ActionArg) ParseToastArguments(string? rawArgs)
    {
        if (string.IsNullOrWhiteSpace(rawArgs))
            return (null, null);

        try
        {
            var parsed = ToastArguments.Parse(rawArgs);
            parsed.TryGetValue("action", out var actionId);
            parsed.TryGetValue("arg", out var actionArg);
            return (
                string.IsNullOrWhiteSpace(actionId) ? null : actionId,
                string.IsNullOrWhiteSpace(actionArg) ? null : actionArg);
        }
        catch
        {
            return (null, null);
        }
    }

    private void OnToastActivated(ToastNotificationActivatedEventArgsCompat e)
    {
        var (actionId, actionArg) = ParseToastArguments(e.Argument);
        if (!string.IsNullOrWhiteSpace(actionId))
            _messenger.Send(new ToastActionActivatedMessage(actionId, actionArg));
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_started)
        {
            try { ToastNotificationManagerCompat.OnActivated -= OnToastActivated; } catch { }
            _started = false;
        }
    }
}
