using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using YTSpotifySync.Views;

namespace YTSpotifySync;

/// <summary>Single window: the sync screen, plus the settings screen reached from it.</summary>
public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        if (AppWindow.TitleBar != null)
        {
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        }

        NavFrame.Navigate(typeof(SyncPage));
    }

    public void ShowSettings()
    {
        if (NavFrame.Content is not SettingsPage)
        {
            NavFrame.Navigate(typeof(SettingsPage));
        }
    }

    public void GoBack()
    {
        if (NavFrame.CanGoBack) NavFrame.GoBack();
    }

    private void TitleBar_BackRequested(TitleBar sender, object args) => GoBack();
}
