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

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(BatchButtonText))]
    public partial int SelectedCount { get; set; }

    [ObservableProperty]
    public partial bool IsBatchRunning { get; set; }

    public bool HasSelection => SelectedCount > 0;
    public string BatchButtonText => $"Enviar selecionados ({SelectedCount})";

    private bool _stopBatch;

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

            foreach (var old in Pending) old.PropertyChanged -= Row_PropertyChanged;
            Pending.Clear();
            foreach (var video in pending)
            {
                var row = new VideoRow(video);
                row.PropertyChanged += Row_PropertyChanged;
                Pending.Add(row);
            }
            UpdateSelectedCount();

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
        ShowError(null);
        try
        {
            await UploadOneAsync(row);
        }
        finally
        {
            IsUploading = false;
            foreach (var other in Pending) other.OtherUploadRunning = false;
        }
    }

    /// <summary>
    /// Uploads the checked videos one after another, oldest first. Stops at the first failure
    /// so a problem (for example a date that did not match) can be looked at before going on.
    /// </summary>
    [RelayCommand]
    public async Task UploadSelectedAsync()
    {
        if (IsUploading) return;
        var batch = Pending.Where(r => r.IsSelected && r.CanUpload).OrderBy(r => r.Video.PublishedAt).ToList();
        if (batch.Count == 0) return;

        IsUploading = true;
        IsBatchRunning = true;
        _stopBatch = false;
        ShowError(null);
        foreach (var r in Pending) r.OtherUploadRunning = true;
        for (int i = 0; i < batch.Count; i++) batch[i].StatusText = $"Na fila ({i + 1} de {batch.Count})";

        int done = 0;
        try
        {
            foreach (var row in batch)
            {
                if (_stopBatch) break;
                row.OtherUploadRunning = false;
                Summary = $"Enviando lote: {done + 1} de {batch.Count} · {row.Title}";
                bool ok = await UploadOneAsync(row);
                row.OtherUploadRunning = true;
                if (!ok)
                {
                    ShowError($"O lote parou em \"{row.Title}\": {row.StatusText}");
                    break;
                }
                row.IsSelected = false;
                done++;
            }
        }
        finally
        {
            foreach (var r in batch.Where(r => r.State == UploadState.Pending)) r.StatusText = string.Empty;
            foreach (var r in Pending) r.OtherUploadRunning = false;
            IsUploading = false;
            IsBatchRunning = false;
            Summary = $"Lote: {done} de {batch.Count} vídeo(s) publicados no Spotify.";
        }
    }

    /// <summary>Stops the batch after the video being uploaded now.</summary>
    [RelayCommand]
    public void StopBatch()
    {
        _stopBatch = true;
        Summary = "O lote vai parar depois do vídeo atual.";
    }

    [RelayCommand]
    public void SelectAll()
    {
        bool select = Pending.Any(r => r.CanUpload && !r.IsSelected);
        foreach (var r in Pending.Where(r => r.CanUpload)) r.IsSelected = select;
    }

    private void Row_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VideoRow.IsSelected)) UpdateSelectedCount();
    }

    private void UpdateSelectedCount() => SelectedCount = Pending.Count(r => r.IsSelected);

    /// <summary>Downloads and publishes one video. Returns true when it was published.</summary>
    private async Task<bool> UploadOneAsync(VideoRow row)
    {
        row.State = UploadState.Working;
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
                row.StatusText = $"Publicado no Spotify com a data {row.Video.PublishedAt.ToLocalTime():dd/MM/yyyy HH:mm}"
                    + (window.ThumbnailAdded ? string.Empty : " · ATENÇÃO: a miniatura não foi aceita, confira no Spotify");
                return true;
            }
            row.State = UploadState.Failed;
            row.StatusText = error;
            return false;
        }
        catch (Exception ex)
        {
            Logger.Log($"Upload of {row.Video.VideoId} failed: {ex}");
            row.State = UploadState.Failed;
            row.StatusText = $"Erro: {FirstLine(ex.Message)}";
            return false;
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
