using System;
using System.Collections.Generic;
using System.Linq;
using YTSpotifySync.Models;

namespace YTSpotifySync.Services;

public class SyncEngine
{
    private const int MinCoreLength = 8;
    private const int MinContainedCoreLength = 15;

    /// <summary>
    /// Holds the most recently calculated sync results for the application.
    /// </summary>
    public List<SyncResult> CurrentResults { get; private set; } = new();

    /// <summary>
    /// Event fired when sync results are updated.
    /// </summary>
    public event EventHandler? ResultsUpdated;

    /// <summary>
    /// Compares a list of YouTube videos with Spotify episodes based on normalized titles.
    /// Uses exact normalized matching with fallback to substring containment.
    /// </summary>
    public List<SyncResult> Compare(List<VideoItem> videos, List<EpisodeItem> episodes)
    {
        var results = new List<SyncResult>();

        // Build dictionary of Spotify episodes by normalized name for fast O(1) lookup
        var epDict = new Dictionary<string, EpisodeItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var ep in episodes)
        {
            if (!string.IsNullOrWhiteSpace(ep.NormalizedName) && !epDict.ContainsKey(ep.NormalizedName))
            {
                epDict[ep.NormalizedName] = ep;
            }
        }

        // Titles without the numbered show prefix ("HQueiros 52 | ..."), which differs between platforms.
        var coreDict = new Dictionary<string, EpisodeItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var ep in episodes)
        {
            string core = Helpers.TitleNormalizer.NormalizeCore(ep.Name);
            if (core.Length >= MinCoreLength) coreDict.TryAdd(core, ep);
        }

        foreach (var video in videos)
        {
            EpisodeItem? matched = null;
            string videoCore = Helpers.TitleNormalizer.NormalizeCore(video.Title);

            // 1. Direct match on normalized title
            if (!string.IsNullOrWhiteSpace(video.NormalizedTitle) && epDict.TryGetValue(video.NormalizedTitle, out var exactMatch))
            {
                matched = exactMatch;
            }
            // 2. Same title after the show prefix (episode numbers differ between YouTube and Spotify)
            else if (videoCore.Length >= MinCoreLength && coreDict.TryGetValue(videoCore, out var coreMatch))
            {
                matched = coreMatch;
            }
            // 3. One core title contains the other ("A História do Mangá" vs "A História do Mangá feat. ...")
            else if (videoCore.Length >= MinContainedCoreLength &&
                     coreDict.FirstOrDefault(kv => kv.Key.Length >= MinContainedCoreLength &&
                         (videoCore.Contains(kv.Key) || kv.Key.Contains(videoCore))).Value is { } containedMatch)
            {
                matched = containedMatch;
            }
            else if (!string.IsNullOrWhiteSpace(video.NormalizedTitle) && video.NormalizedTitle.Length >= 5)
            {
                // 2. Fallback: Check if one contains the other (e.g. video title with "ao vivo" tag removed or added)
                matched = episodes.FirstOrDefault(e =>
                    !string.IsNullOrWhiteSpace(e.NormalizedName) &&
                    (e.NormalizedName.Contains(video.NormalizedTitle) || video.NormalizedTitle.Contains(e.NormalizedName)));
            }

            var status = matched != null ? SyncStatus.Synced : SyncStatus.Pending;
            results.Add(new SyncResult(video, matched, status));
        }

        CurrentResults = results;
        ResultsUpdated?.Invoke(this, EventArgs.Empty);

        return results;
    }

    /// <summary>
    /// Updates status of a video in the current results.
    /// </summary>
    public void UpdateStatus(string videoId, SyncStatus newStatus)
    {
        var item = CurrentResults.FirstOrDefault(r => r.Video.VideoId == videoId);
        if (item != null)
        {
            item.Status = newStatus;
            ResultsUpdated?.Invoke(this, EventArgs.Empty);
        }
    }
}
