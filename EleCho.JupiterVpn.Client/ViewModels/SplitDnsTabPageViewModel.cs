using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using EleCho.JupiterVpn.Client.Messages;
using EleCho.JupiterVpn.Client.Models;
using EleCho.JupiterVpn.Client.Services;

namespace EleCho.JupiterVpn.Client.ViewModels;

public sealed partial class SplitDnsTabPageViewModel : TabPageViewModel
{
    private readonly WindowsSplitDnsService _service;
    private readonly IMessenger _messenger;
    public ObservableCollection<SplitDnsRule> Rules { get; } = [];
    public bool IsSupported => OperatingSystem.IsWindows();
    public bool IsEmpty => Rules.Count == 0;
    public bool ShowEmptyState => IsEmpty && !IsLoading && string.IsNullOrEmpty(ErrorMessage);

    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowEmptyState))] public partial bool IsLoading { get; private set; }
    [ObservableProperty] public partial SplitDnsRule? SelectedRule { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowEmptyState))] public partial string ErrorMessage { get; set; } = "";

    public SplitDnsTabPageViewModel(WindowsSplitDnsService service, IMessenger messenger) : base("Split DNS")
        => (_service, _messenger) = (service, messenger);

    public override void OnActivated()
    {
        if (CanOperate()) _ = RefreshCommand.ExecuteAsync(null);
    }

    private bool CanOperate() => IsSupported && !IsBusy;
    private bool CanEdit() => CanOperate() && SelectedRule is { CanEdit: true };
    private bool CanDelete() => CanOperate() && SelectedRule is { CanDelete: true };

    partial void OnIsBusyChanged(bool value) => RefreshCommands();
    partial void OnSelectedRuleChanged(SplitDnsRule? value) => RefreshCommands();

    private void RefreshCommands()
    {
        RefreshCommand.NotifyCanExecuteChanged();
        NewRuleCommand.NotifyCanExecuteChanged();
        EditRuleCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
    }

    private void ShowState(SplitDnsSystemState state)
    {
        var selectedId = string.IsNullOrEmpty(state.ChangedRuleId) ? SelectedRule?.Id : state.ChangedRuleId;
        Rules.Clear();
        foreach (var rule in state.Rules) Rules.Add(rule);
        SelectedRule = Rules.FirstOrDefault(rule => rule.Id == selectedId);
        ErrorMessage = state.Warning;
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ShowEmptyState));
    }

    [RelayCommand(CanExecute = nameof(CanOperate))]
    private Task NewRuleAsync() => OpenEditorAsync(null);

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private Task EditRuleAsync() => OpenEditorAsync(SelectedRule);

    private async Task OpenEditorAsync(SplitDnsRule? rule)
    {
        IsBusy = true;
        try
        {
            var state = await _messenger.Send(new EditSplitDnsRuleMessage(rule));
            if (state is null) return;
            ShowState(state);
        }
        catch (Exception ex) { ErrorMessage = ex.Message; }
        finally { IsBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanOperate))]
    private async Task RefreshAsync()
    {
        IsBusy = true;
        IsLoading = true;
        ErrorMessage = "";
        try
        {
            ShowState(await _service.ReadAsync());
        }
        catch (Exception ex) { ErrorMessage = ex.Message; }
        finally
        {
            IsLoading = false;
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanDelete))]
    private async Task DeleteAsync()
    {
        var rule = SelectedRule!;
        IsBusy = true;
        ErrorMessage = "";
        try
        {
            if (!await _messenger.Send(new ConfirmDialogMessage(
                $"删除 DNS 规则：{rule.NamespaceText}？", "删除 DNS 规则"))) return;
            var state = await _service.DeleteAsync(rule);
            ShowState(state);
        }
        catch (Exception ex) { ErrorMessage = ex.Message; }
        finally { IsBusy = false; }
    }
}
