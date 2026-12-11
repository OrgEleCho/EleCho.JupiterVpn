using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EleCho.JupiterVpn.Client.Models;

namespace EleCho.JupiterVpn.Client.ViewModels;

public partial class TailscaleProfileDialogViewModel : ViewModelBase
{
    [ObservableProperty] public partial string ProfileName { get; set; } = "Tailscale";
    [ObservableProperty] public partial string ControlUrl { get; set; } = "";
    [ObservableProperty] public partial string AuthKey { get; set; } = "";
    [ObservableProperty] public partial string Hostname { get; set; } = "";
    [ObservableProperty] public partial bool AcceptRoutes { get; set; } = true;
    [ObservableProperty] public partial bool AcceptDns { get; set; } = true;
    [ObservableProperty] public partial bool AutoConnectOnStartup { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasError))]
    public partial string ErrorMessage { get; set; } = "";

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    public bool IsEditMode { get; }
    public string DialogTitle => IsEditMode ? "编辑 Tailscale 配置" : "新建 Tailscale 配置";
    public Guid? ProfileId { get; }
    public bool? DialogResult { get; private set; }
    public Action? CloseAction { get; set; }

    private readonly TailscaleProfile? _source;

    public TailscaleProfileDialogViewModel()
    {
    }

    public TailscaleProfileDialogViewModel(TailscaleProfile profile)
    {
        _source = profile;
        IsEditMode = true;
        ProfileId = profile.Id;
        ProfileName = profile.Name;
        ControlUrl = profile.ControlUrl;
        AuthKey = profile.AuthKey;
        Hostname = profile.Hostname;
        AcceptRoutes = profile.AcceptRoutes;
        AcceptDns = profile.AcceptDns;
        AutoConnectOnStartup = profile.AutoConnectOnStartup;
    }

    public TailscaleProfile ToProfile() => new()
    {
        Id = ProfileId ?? Guid.NewGuid(),
        Name = ProfileName.Trim(),
        AdapterName = _source?.AdapterName ?? TailscaleProfile.DefaultAdapterName,
        ControlUrl = ControlUrl.Trim().TrimEnd('/'),
        AuthKey = AuthKey.Trim(),
        Hostname = Hostname.Trim(),
        AcceptRoutes = AcceptRoutes,
        AcceptDns = AcceptDns,
        AutoConnectOnStartup = AutoConnectOnStartup,
        // 出口节点在状态页里选，编辑配置时保持原样
        ExitNodeId = _source?.ExitNodeId ?? "",
        ExitNodeAllowLanAccess = _source?.ExitNodeAllowLanAccess ?? false,
    };

    partial void OnControlUrlChanged(string value) => ErrorMessage = "";

    [RelayCommand]
    private void Confirm()
    {
        var url = ControlUrl.Trim();
        if (url.Length > 0 && !(Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"))
        {
            ErrorMessage = "控制服务器地址要填完整的网址，例如 https://headscale.example.com";
            return;
        }
        if (string.IsNullOrWhiteSpace(ProfileName))
            ProfileName = "Tailscale";

        DialogResult = true;
        CloseAction?.Invoke();
    }

    [RelayCommand]
    private void Cancel()
    {
        DialogResult = false;
        CloseAction?.Invoke();
    }
}
