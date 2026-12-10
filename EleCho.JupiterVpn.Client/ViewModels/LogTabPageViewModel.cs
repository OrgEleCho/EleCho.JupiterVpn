using System;
using CommunityToolkit.Mvvm.Input;
using EleCho.JupiterVpn.Client.Services;

namespace EleCho.JupiterVpn.Client.ViewModels;

public sealed partial class LogTabPageViewModel : TabPageViewModel
{
    private readonly AppLogService _logService;

    public LogTabPageViewModel(AppLogService logService) : base("日志")
    {
        _logService = logService;
        _logService.ContentChanged += (_, _) => OnPropertyChanged(nameof(LogContent));
    }

    public string LogContent => _logService.Content;

    [RelayCommand]
    private void ClearLog() => _logService.Clear();
}
