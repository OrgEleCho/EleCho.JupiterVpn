namespace EleCho.JupiterVpn.Client.ViewModels;

public abstract partial class TabPageViewModel : ViewModelBase
{
    public string Title { get; }

    protected TabPageViewModel(string title)
    {
        Title = title;
    }

    public virtual void OnActivated()
    {
    }

    public virtual void OnDeactivated()
    {
    }
}
