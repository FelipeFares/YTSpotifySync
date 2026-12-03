using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using YTSpotifySync.Models;
using YTSpotifySync.ViewModels;

namespace YTSpotifySync.Views;

public sealed partial class SyncPage : Page
{
    public SyncViewModel ViewModel { get; }

    private static bool _settingsOpenedOnce;

    public SyncPage()
    {
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Required;
        ViewModel = App.Services.GetRequiredService<SyncViewModel>();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (!ViewModel.IsConfigured)
        {
            ViewModel.Summary = "Configure o canal do YouTube e o podcast do Spotify (botão de engrenagem) para começar.";
            if (!_settingsOpenedOnce)
            {
                _settingsOpenedOnce = true;
                // Navigating from inside OnNavigatedTo is unreliable; do it once this navigation completes.
                DispatcherQueue.TryEnqueue(() => App.MainWindowInstance?.ShowSettings());
            }
            return;
        }
        if (ViewModel.Pending.Count == 0 && !ViewModel.IsLoading)
        {
            await ViewModel.RefreshAsync();
            // Test-only: YTSS_AUTO_UPLOAD=<videoId> starts that upload after the first refresh.
            string? auto = System.Environment.GetEnvironmentVariable("YTSS_AUTO_UPLOAD");
            var row = System.Linq.Enumerable.FirstOrDefault(ViewModel.Pending, r => r.Video.VideoId == auto);
            if (row != null) await ViewModel.UploadAsync(row);
        }
    }

    private void Settings_Click(object sender, RoutedEventArgs e) => App.MainWindowInstance?.ShowSettings();

    private async void Upload_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VideoRow row })
        {
            await ViewModel.UploadAsync(row);
        }
    }
}
