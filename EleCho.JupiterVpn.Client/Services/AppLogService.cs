using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using EleCho.JupiterVpn.Client.Messages;

namespace EleCho.JupiterVpn.Client.Services;

public sealed class AppLogService
{
    private const int MaxLogLines = 2000;
    private readonly Queue<string> _lines = new();
    private readonly IMessenger _messenger;
    private readonly object _sync = new();
    private int _notifyScheduled;

    public AppLogService(IMessenger messenger)
    {
        _messenger = messenger;
    }

    public string Content { get; private set; } = string.Empty;

    public event EventHandler? ContentChanged;

    public void Append(string profileName, string message)
    {
        var timestamp = DateTime.Now.ToString("HH:mm:ss");
        var line = $"[{timestamp}] {message}";

        lock (_sync)
        {
            _lines.Enqueue(line);
            Content += line + "\n";

            var trimmed = false;
            while (_lines.Count > MaxLogLines)
            {
                _lines.Dequeue();
                trimmed = true;
            }

            if (trimmed)
            {
                Content = string.Join("\n", _lines);
                if (_lines.Count > 0)
                    Content += "\n";
            }
        }

        ScheduleContentChanged();

        _messenger.Send(new LogMessage(profileName, message));
    }

    public void Clear()
    {
        lock (_sync)
        {
            _lines.Clear();
            Content = string.Empty;
        }
        RaiseContentChanged();
    }

    private void ScheduleContentChanged()
    {
        if (Interlocked.Exchange(ref _notifyScheduled, 1) == 1)
            return;

        _ = Task.Run(async () =>
        {
            await Task.Delay(120);

            Interlocked.Exchange(ref _notifyScheduled, 0);
            RaiseContentChanged();
        });
    }

    private void RaiseContentChanged()
    {
        if (Dispatcher.UIThread.CheckAccess())
            ContentChanged?.Invoke(this, EventArgs.Empty);
        else
            Dispatcher.UIThread.Post(() => ContentChanged?.Invoke(this, EventArgs.Empty));
    }
}
