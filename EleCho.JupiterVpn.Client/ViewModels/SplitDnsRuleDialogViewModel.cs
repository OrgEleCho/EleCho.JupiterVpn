using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EleCho.JupiterVpn.Client.Models;
using EleCho.JupiterVpn.Client.Services;

namespace EleCho.JupiterVpn.Client.ViewModels;

public sealed partial class SplitDnsRuleDialogViewModel : ViewModelBase
{
    private readonly WindowsSplitDnsService _service;
    private readonly string _id;
    private readonly string _revision;
    public string Title => _id.Length == 0 ? "新增 DNS 规则" : "编辑 DNS 规则";
    public SplitDnsSystemState? Result { get; private set; }
    public Action? CloseAction { get; set; }

    [ObservableProperty] public partial string NamespaceText { get; set; } = "";
    [ObservableProperty] public partial string DnsServersText { get; set; } = "";
    [ObservableProperty] public partial string DisplayName { get; set; } = "";
    [ObservableProperty] public partial string Comment { get; set; } = "";
    [ObservableProperty] public partial string ErrorMessage { get; set; } = "";
    [ObservableProperty] public partial bool IsBusy { get; set; }

    public SplitDnsRuleDialogViewModel(WindowsSplitDnsService service, SplitDnsRule? rule = null)
    {
        _service = service;
        _id = rule?.Id ?? "";
        _revision = rule?.Revision ?? "";
        NamespaceText = string.Join(Environment.NewLine, rule?.Namespaces ?? []);
        DnsServersText = string.Join(", ", rule?.DnsServers ?? []);
        DisplayName = rule?.DisplayName ?? "";
        Comment = rule?.Comment ?? "";
    }

    private bool CanOperate() => !IsBusy;
    partial void OnIsBusyChanged(bool value)
    {
        SaveCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanOperate))]
    private async Task SaveAsync()
    {
        IsBusy = true;
        ErrorMessage = "";
        try
        {
            var result = await _service.SaveAsync(new SplitDnsRule
            {
                Id = _id, Revision = _revision, DisplayName = DisplayName, Comment = Comment,
                Namespaces = SplitDnsConfiguration.SplitEntries(NamespaceText),
                DnsServers = SplitDnsConfiguration.SplitEntries(DnsServersText)
            });
            Result = result;
            CloseAction?.Invoke();
        }
        catch (Exception ex) { ErrorMessage = ex.Message; }
        finally { IsBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanOperate))]
    private void Cancel() => CloseAction?.Invoke();
}
