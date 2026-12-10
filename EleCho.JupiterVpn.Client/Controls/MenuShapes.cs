using System.Linq;
using Avalonia;
using Material3Expressive.Components;

namespace EleCho.JupiterVpn.Client.Controls;

/// <summary>
/// 分组菜单的形状. M3E 分组菜单里第一组上角大, 最后一组下角大, 中间的组四角都小; 组里第一项和最后一项的
/// 高亮块要跟着组的外框走, 否则悬停时高亮块的圆角和外框对不上. 库的 MenuDefaults 只按项的序号给固定值
/// (第一项上角 12, 最后一项下角 12, 只有一项时用默认小圆角), 中间组和只有一项的组都对不上,
/// 这里按组的外框推算: 项比外框往里缩 <see cref="ItemInset"/>, 圆角也小这么多.
/// 组离开悬停后的形状 (InactiveShape) 和原形状一样: 库默认离开后变成小圆角, 指针每次进出组都用
/// 带回弹的弹簧来回变形, 阴影跟着重画, 桌面上看起来是菜单闪了几下
/// </summary>
public static class MenuShapes
{
    // 和库的 MenuDefaults 一致: 外侧 16, 组和组相接的一侧 8, 项默认 4
    private const double OuterCorner = 16;
    private const double InnerCorner = 8;
    private const double ItemCorner = 4;
    private const double ItemInset = 4;

    public static void Apply(DropdownMenuPopup popup)
    {
        var groups = popup.Items.OfType<DropdownMenuGroup>().ToArray();
        for (var i = 0; i < groups.Length; i++)
        {
            var groupTop = i == 0 ? OuterCorner : InnerCorner;
            var groupBottom = i == groups.Length - 1 ? OuterCorner : InnerCorner;
            var groupShape = new CornerRadius(groupTop, groupTop, groupBottom, groupBottom);
            groups[i].Shapes = new MenuGroupShapes(groupShape, groupShape);

            var items = groups[i].Items.OfType<DropdownMenuItem>().ToArray();
            // 组的第一个元素是标题 (DropdownMenuGroupLabel) 时, 第一项上面还有标题, 不贴着外框
            var hasLabelAbove = groups[i].Items.OfType<object>().FirstOrDefault() is not DropdownMenuItem;
            for (var j = 0; j < items.Length; j++)
            {
                var top = j == 0 && !hasLabelAbove ? groupTop - ItemInset : ItemCorner;
                var bottom = j == items.Length - 1 ? groupBottom - ItemInset : ItemCorner;
                // 四角都是默认值时不设, 保留库按 token 取的形状
                items[j].Shapes = top == ItemCorner && bottom == ItemCorner
                    ? null
                    : new MenuItemShapes(new CornerRadius(top, top, bottom, bottom));
            }
        }
    }
}
