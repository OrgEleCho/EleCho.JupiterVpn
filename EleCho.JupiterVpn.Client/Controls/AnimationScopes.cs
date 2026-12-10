using System;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using ComposeAnimation;

namespace EleCho.JupiterVpn.Client.Controls;

/// <summary>
/// Material 控件 (菜单项, 按钮等) 挂上可视树时要从所在 TopLevel 取动画作用域, 没有就抛异常.
/// 主窗口在构造时自己初始化; 普通弹出层继承所属窗口的作用域. 但 Windows 托盘菜单是一个没有父窗口的
/// 独立弹出窗口, 它的菜单项会因为没有作用域而抛异常, 整个进程随之退出.
/// 这里在任何控件应用模板时检查所在 TopLevel, 没有作用域就补上 (模板先于子元素挂树, 所以来得及)
/// </summary>
internal static class AnimationScopes
{
    private static readonly ConditionalWeakTable<TopLevel, object> Ready = new();

    public static void EnsureForAllTopLevels()
    {
        TemplatedControl.TemplateAppliedEvent.AddClassHandler<TemplatedControl>((control, _) => Ensure(control));
    }

    private static void Ensure(Control control)
    {
        if (TopLevel.GetTopLevel(control) is not { } top || Ready.TryGetValue(top, out _))
            return;

        // 有父窗口的弹出层自动继承父窗口的作用域, 不能另建
        if (top is PopupRoot { ParentTopLevel: not null })
        {
            Ready.AddOrUpdate(top, true);
            return;
        }

        try
        {
            AnimationScope.GetRoot(top);
        }
        catch (InvalidOperationException)
        {
            AnimationScope.Initialize(top);
        }

        Ready.AddOrUpdate(top, true);
    }
}
