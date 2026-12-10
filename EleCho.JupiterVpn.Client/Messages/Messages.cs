// EleCho.JupiterVpn.Client - Messenger 消息定义

using CommunityToolkit.Mvvm.Messaging.Messages;
using EleCho.JupiterVpn.Client.Models;

namespace EleCho.JupiterVpn.Client.Messages;

#region 对话框请求消息

/// <summary>
/// 选择 VPN 协议对话框请求
/// </summary>
public sealed class SelectProtocolDialogMessage : AsyncRequestMessage<VpnProtocolType?>;

/// <summary>
/// 创建配置对话框请求
/// </summary>
public sealed class CreateProfileDialogMessage : AsyncRequestMessage<VpnProfile?>
{
    public VpnProtocolType ProtocolType { get; }

    public CreateProfileDialogMessage(VpnProtocolType protocolType)
    {
        ProtocolType = protocolType;
    }
}

/// <summary>
/// 编辑配置对话框请求
/// </summary>
public sealed class EditProfileDialogMessage : AsyncRequestMessage<bool>
{
    public VpnProfile Profile { get; }

    public EditProfileDialogMessage(VpnProfile profile)
    {
        Profile = profile;
    }
}

public sealed class EditSplitDnsRuleMessage(SplitDnsRule? rule) : AsyncRequestMessage<SplitDnsSystemState?>
{
    public SplitDnsRule? Rule { get; } = rule;
}

/// <summary>
/// 确认对话框请求
/// </summary>
public sealed class ConfirmDialogMessage : AsyncRequestMessage<bool>
{
    public string Title { get; }
    public string Message { get; }

    public ConfirmDialogMessage(string message, string title = "确认")
    {
        Message = message;
        Title = title;
    }
}

/// <summary>
/// 打开文件对话框请求
/// </summary>
public sealed class OpenFileDialogMessage : AsyncRequestMessage<string?>
{
    public string Title { get; }
    public string[] Filters { get; }

    public OpenFileDialogMessage(string title, params string[] filters)
    {
        Title = title;
        Filters = filters;
    }
}

/// <summary>
/// 保存文件对话框请求
/// </summary>
public sealed class SaveFileDialogMessage : AsyncRequestMessage<string?>
{
    public string Title { get; }
    public string SuggestedFileName { get; }
    public string[]? Filters { get; }

    public SaveFileDialogMessage(string title, string suggestedFileName, params string[] filters)
    {
        Title = title;
        SuggestedFileName = suggestedFileName;
        Filters = filters is { Length: > 0 } ? filters : null;
    }
}

/// <summary>
/// 复制文本到剪贴板请求
/// </summary>
public sealed class CopyTextToClipboardMessage : AsyncRequestMessage<bool>
{
    public string Text { get; }

    public CopyTextToClipboardMessage(string text)
    {
        Text = text;
    }
}

/// <summary>
/// 编辑 WireGuard 原始配置对话框请求
/// </summary>
public sealed class EditWireGuardRawConfigMessage : AsyncRequestMessage<bool>
{
    public WireGuardProfile Profile { get; }

    public EditWireGuardRawConfigMessage(WireGuardProfile profile)
    {
        Profile = profile;
    }
}

#endregion

#region 通知消息

/// <summary>
/// 显示主窗口消息
/// </summary>
public sealed class ShowMainWindowMessage;

/// <summary>
/// 退出应用消息
/// </summary>
public sealed class ExitApplicationMessage;

/// <summary>
/// VPN 连接状态变更消息
/// </summary>
public sealed class VpnConnectionStateChangedMessage
{
    public VpnProfile Profile { get; }
    public bool IsConnected { get; }

    public VpnConnectionStateChangedMessage(VpnProfile profile, bool isConnected)
    {
        Profile = profile;
        IsConnected = isConnected;
    }
}

/// <summary>
/// 日志消息
/// </summary>
public sealed class LogMessage
{
    public string ProfileName { get; }
    public string Message { get; }
    public DateTime Timestamp { get; }

    public LogMessage(string profileName, string message)
    {
        ProfileName = profileName;
        Message = message;
        Timestamp = DateTime.Now;
    }
}

/// <summary>
/// 状态消息更新
/// </summary>
public sealed class StatusMessage
{
    public string Message { get; }

    public StatusMessage(string message)
    {
        Message = message;
    }
}

#endregion
