using System;
using Avalonia;
using Avalonia.Controls;

namespace EleCho.JupiterVpn.Client.Controls;

/// <summary>
/// 要求拿到全部可用宽度的面板. 有些宿主按子元素的期望宽度摆放它: 列表项的内容槽,
/// 以及平滑滚动的 presenter (它还会把较窄的子元素按居中布局,
/// 却画在左边). 包在这个面板里, 子元素就能拿满宽度, 在其中拉伸, 右对齐或居中
/// </summary>
public class FillWidthPanel : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        var desired = base.MeasureOverride(availableSize);
        return double.IsFinite(availableSize.Width)
            ? desired.WithWidth(Math.Max(desired.Width, availableSize.Width))
            : desired;
    }
}
