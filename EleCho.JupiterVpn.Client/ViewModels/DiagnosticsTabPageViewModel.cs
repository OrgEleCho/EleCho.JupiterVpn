using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using EleCho.JupiterVpn.Client.Messages;
using EleCho.JupiterVpn.Client.Services;

namespace EleCho.JupiterVpn.Client.ViewModels;

public sealed partial class DiagnosticsTabPageViewModel : TabPageViewModel
{
    private readonly DiagnosticsService _diagnosticsService;
    private readonly IMessenger _messenger;

    [ObservableProperty] public partial string DiagnosticsText { get; set; } = string.Empty;
    [ObservableProperty] public partial string DiagnosticsStatus { get; set; } = string.Empty;

    public DiagnosticsTabPageViewModel(DiagnosticsService diagnosticsService, IMessenger messenger) : base("诊断")
    {
        _diagnosticsService = diagnosticsService;
        _messenger = messenger;
    }

    [RelayCommand]
    private async Task RefreshDiagnosticsAsync()
    {
        DiagnosticsStatus = "收集中...";
        try
        {
            DiagnosticsText = await _diagnosticsService.BuildDiagnosticsAsync();
            DiagnosticsStatus = $"更新于 {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            DiagnosticsText = $"诊断信息生成失败: {ex}\n";
            DiagnosticsStatus = "失败";
        }
    }

    [RelayCommand]
    private async Task CopyDiagnosticsAsync()
    {
        if (string.IsNullOrWhiteSpace(DiagnosticsText))
            await RefreshDiagnosticsAsync();

        try
        {
            _ = await _messenger.Send(new CopyTextToClipboardMessage(DiagnosticsText));
        }
        catch
        {
        }
    }

    [RelayCommand]
    private async Task ExportDiagnosticsAsync()
    {
        if (string.IsNullOrWhiteSpace(DiagnosticsText))
            await RefreshDiagnosticsAsync();

        var suggested = $"JupiterVpn-Diag-{DateTime.Now:yyyyMMdd-HHmmss}.txt";
        var path = await _messenger.Send(new SaveFileDialogMessage("导出诊断信息", suggested, "*.txt"));
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            await File.WriteAllTextAsync(path, DiagnosticsText, Encoding.UTF8);
            DiagnosticsStatus = $"已导出 {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            DiagnosticsStatus = $"导出失败: {ex.Message}";
        }
    }
}
