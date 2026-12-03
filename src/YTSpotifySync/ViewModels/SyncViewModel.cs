using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using YTSpotifySync.Models;
using YTSpotifySync.Services;
using YTSpotifySync.Views;

namespace YTSpotifySync.ViewModels;

/// <summary>
/// The single sync screen: lists YouTube videos that are not on Spotify yet and publishes
/// one of them with a click (download → upload → same publish date as on YouTube).
/// </summary>
public partial class SyncViewModel : ObservableObject
{
    private readonly SettingsService _settings;
    private readonly YouTubeService _youtube;
    private readonly SpotifyService _spotify;
    private readonly SyncEngine _syncEngine;
    private readonly DownloadService _downloads;
    private readonly PublishedStore _published;

    private static readonly TimeSpan MinEpisodeDuration = TimeSpan.FromMinutes(3);

    public ObservableCollection<VideoRow> Pending { get; } = new();

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool IsUploading { get; set; }

    [ObservableProperty]
    public partial string Summary { get; set; } = "Clique em Atualizar para buscar os vídeos do YouTube.";

    [ObservableProperty]
    public partial string ErrorMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasError { get; set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    public SyncViewModel(
        SettingsService settings, YouTubeService youtube, SpotifyService spotify,
        SyncEngine syncEngine, DownloadService downloads, PublishedStore published)
    {
        _settings = settings;
        _youtube = youtube;
        _spotify = spotify;
        _syncEngine = syncEngine;
        _downloads = downloads;
        _published = published;
    }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(_settings.YouTubeApiKey) &&
        !string.IsNullOrWhiteSpace(_settings.YouTubeChannelId) &&
        !string.IsNullOrWhiteSpace(_settings.SpotifyRssUrl) &&
        !string.IsNullOrWhiteSpace(_settings.SpotifyShowId);

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (IsLoading || IsUploading) return;
        IsLoading = true;
        ShowError(null);
        Summary = "Buscando vídeos do YouTube e episódios do Spotify...";

        try
        {
            var videosTask = _youtube.GetAllVideosAsync();
            var episodesTask = _spotify.GetAllEpisodesAsync();
            await Task.WhenAll(videosTask, episodesTask);

            var results = _syncEngine.Compare(videosTask.Result, episodesTask.Result);
            // Shorts and very short videos (test streams, quick notices) are not podcast episodes.
            var pending = results
                .Where(r => r.IsPending && !_published.Contains(r.Video.VideoId))
                .Select(r => r.Video)
                .Where(v => v.Type != VideoType.Short && v.Duration >= MinEpisodeDuration)
                .OrderByDescending(v => v.PublishedAt)
                .ToList();

            Pending.Clear();
            foreach (var video in pending) Pending.Add(new VideoRow(video));

            int onSpotify = results.Count(r => r.IsSynced) + results.Count(r => r.IsPending && _published.Contains(r.Video.VideoId));
            Summary = pending.Count == 0
                ? $"Tudo sincronizado: nenhum vídeo do YouTube falta no Spotify ({onSpotify} já estão lá)."
                : $"{pending.Count} vídeo(s) do YouTube ainda não estão no Spotify · {onSpotify} já estão lá.";
            IsEmpty = pending.Count == 0;
        }
        catch (Exception ex)
        {
            Logger.Log($"Refresh failed: {ex}");
            ShowError($"Não foi possível atualizar: {ex.Message}");
            Summary = "Erro ao buscar os vídeos.";
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    public async Task UploadAsync(VideoRow row)
    {
        if (row == null || IsUploading || !row.CanUpload) return;

        IsUploading = true;
        foreach (var other in Pending) other.OtherUploadRunning = other != row;
        row.State = UploadState.Working;
        ShowError(null);

        try
        {
            string dir = _settings.DownloadDirectory;
            Directory.CreateDirectory(dir);

            row.StatusText = "Baixando miniatura...";
            string? thumb = await _downloads.DownloadThumbnailAsync(row.Video.ThumbnailUrl, dir, row.Video.VideoId);

            row.StatusText = "Baixando vídeo do YouTube...";
            var progress = new Progress<double>(pct =>
            {
                row.Progress = pct;
                row.StatusText = $"Baixando vídeo do YouTube: {pct:F0}%";
            });
            string media = await _downloads.DownloadVideoAsync(row.Video, dir, progress);
            if (string.IsNullOrEmpty(media) || !File.Exists(media))
                throw new Exception("o yt-dlp terminou mas o arquivo MP4 não foi encontrado.");

            row.Progress = 100;
            row.StatusText = "Abrindo o Spotify...";
            var window = new SpotifyWebWindow(_settings.SpotifyShowId);
            window.Activate();
            string? error = await window.PublishAsync(row.Video, media, thumb, new Progress<string>(s => row.StatusText = s));

            if (error == null)
            {
                _published.Add(row.Video.VideoId);
                row.State = UploadState.Published;
                row.StatusText = $"Publicado no Spotify com a data {row.Video.PublishedAt.ToLocalTime():dd/MM/yyyy HH:mm}";
            }
            else
            {
                row.State = UploadState.Failed;
                row.StatusText = error;
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"Upload of {row.Video.VideoId} failed: {ex}");
            row.State = UploadState.Failed;
            row.StatusText = $"Erro: {FirstLine(ex.Message)}";
        }
        finally
        {
            IsUploading = false;
            foreach (var other in Pending) other.OtherUploadRunning = false;
        }
    }

    private void ShowError(string? message)
    {
        ErrorMessage = message ?? string.Empty;
        HasError = !string.IsNullOrEmpty(message);
    }

    private static string FirstLine(string s)
    {
        var lines = s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // yt-dlp errors: the useful line is the one starting with ERROR:
        return lines.FirstOrDefault(l => l.StartsWith("ERROR:")) ?? lines.FirstOrDefault() ?? s;
    }
}
