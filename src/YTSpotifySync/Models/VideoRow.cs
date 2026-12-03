using CommunityToolkit.Mvvm.ComponentModel;

namespace YTSpotifySync.Models;

public enum UploadState
{
    Pending,
    Working,
    Published,
    Failed
}

/// <summary>One YouTube video that is not on Spotify yet, as shown on the sync screen.</summary>
public partial class VideoRow : ObservableObject
{
    public VideoRow(VideoItem video)
    {
        Video = video;
    }

    public VideoItem Video { get; }

    public string Title => Video.Title;
    public string ThumbnailUrl => Video.ThumbnailUrl;
    public string Info => $"{Video.TypeDisplayName} · {Video.DurationFormatted} · publicado em {Video.PublishedAtFormatted}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWorking), nameof(CanUpload), nameof(IsPublished))]
    public partial UploadState State { get; set; } = UploadState.Pending;

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial double Progress { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUpload))]
    public partial bool OtherUploadRunning { get; set; }

    /// <summary>Checked for a batch upload.</summary>
    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    public bool IsWorking => State == UploadState.Working;
    public bool IsPublished => State == UploadState.Published;
    public bool CanUpload => State is UploadState.Pending or UploadState.Failed && !OtherUploadRunning;
}
