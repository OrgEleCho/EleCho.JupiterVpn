using System;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using EleCho.JupiterVpn.Client.ViewModels;

namespace EleCho.JupiterVpn.Client.Views.Tabs;

public partial class LogTabView : UserControl
{
    private LogTabPageViewModel? _viewModel;

    public LogTabView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => ScrollToEndLater();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel is not null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = DataContext as LogTabPageViewModel;
        if (_viewModel is not null)
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    /// <summary>新日志到来时, 如果原本就在底部, 继续跟到底部; 正在往上翻看时不打扰</summary>
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(LogTabPageViewModel.LogContent))
            return;

        var viewer = LogScrollViewer;
        var atBottom = viewer.Offset.Y >= viewer.Extent.Height - viewer.Viewport.Height - 24;
        if (atBottom)
            ScrollToEndLater();
    }

    private void ScrollToEndLater() => Dispatcher.UIThread.Post(() => LogScrollViewer.ScrollToEnd(), DispatcherPriority.Background);

    private void ScrollToEnd_Click(object? sender, RoutedEventArgs e) => LogScrollViewer.ScrollToEnd();
}
