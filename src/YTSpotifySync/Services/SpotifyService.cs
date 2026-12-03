using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using YTSpotifySync.Models;

namespace YTSpotifySync.Services;

/// <summary>
/// Reads the podcast episode list from the show's public RSS feed
/// (Spotify for Creators: https://anchor.fm/s/{id}/podcast/rss).
/// The Spotify Web API is no longer used: it now requires a Premium account
/// for developer apps, and the feed carries everything the comparison needs.
/// </summary>
public partial class SpotifyService
{
    private static readonly XNamespace Itunes = "http://www.itunes.com/dtds/podcast-1.0.dtd";
    private static readonly HttpClient Http = CreateHttpClient();

    private readonly SettingsService _settingsService;

    public SpotifyService(SettingsService settingsService)
    {
        _settingsService = settingsService;
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("YTSpotifySync/1.0");
        return client;
    }

    /// <summary>Validates that the configured RSS URL returns a podcast feed.</summary>
    public async Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var channel = await LoadChannelAsync(cancellationToken);
            return channel != null;
        }
        catch (Exception ex)
        {
            Logger.Log($"Spotify RSS test failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Fetches all episodes listed in the podcast RSS feed.</summary>
    public async Task<List<EpisodeItem>> GetAllEpisodesAsync(
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        progress?.Report("Lendo feed RSS do podcast...");
        var channel = await LoadChannelAsync(cancellationToken);
        if (channel == null) return new List<EpisodeItem>();

        var result = channel.Elements("item").Select(ParseItem).ToList();

        progress?.Report($"{result.Count} episódios carregados do Spotify (RSS).");
        return result.OrderByDescending(e => e.ReleaseDate).ToList();
    }

    private async Task<XElement?> LoadChannelAsync(CancellationToken cancellationToken)
    {
        string url = _settingsService.SpotifyRssUrl?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(url)) return null;

        await using var stream = await Http.GetStreamAsync(url, cancellationToken);
        var doc = await XDocument.LoadAsync(stream, LoadOptions.None, cancellationToken);
        return doc.Root?.Element("channel");
    }

    internal static EpisodeItem ParseItem(XElement item)
    {
        string title = item.Element("title")?.Value.Trim() ?? "Sem título";
        string guid = item.Element("guid")?.Value.Trim() ?? string.Empty;
        string link = item.Element("link")?.Value.Trim() ?? string.Empty;
        string description = StripHtml(item.Element("description")?.Value ?? string.Empty);
        string imageUrl = item.Element(Itunes + "image")?.Attribute("href")?.Value ?? string.Empty;

        DateTime releaseDate = DateTime.MinValue;
        if (DateTimeOffset.TryParse(item.Element("pubDate")?.Value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var parsed))
        {
            releaseDate = parsed.LocalDateTime;
        }

        return new EpisodeItem(
            EpisodeId: string.IsNullOrEmpty(guid) ? link : guid,
            Name: title,
            Description: description,
            ImageUrl: imageUrl,
            ReleaseDate: releaseDate,
            Duration: ParseDuration(item.Element(Itunes + "duration")?.Value),
            EpisodeUrl: link);
    }

    /// <summary>itunes:duration may be "HH:MM:SS", "MM:SS" or plain seconds.</summary>
    internal static TimeSpan ParseDuration(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return TimeSpan.Zero;

        var parts = value.Trim().Split(':');
        int seconds = 0;
        foreach (var part in parts)
        {
            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n)) return TimeSpan.Zero;
            seconds = seconds * 60 + n;
        }
        return TimeSpan.FromSeconds(seconds);
    }

    private static string StripHtml(string html)
    {
        string text = HtmlTagRegex().Replace(html, " ");
        text = System.Net.WebUtility.HtmlDecode(text);
        return WhitespaceRegex().Replace(text, " ").Trim();
    }

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
