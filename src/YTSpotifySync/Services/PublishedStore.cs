using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace YTSpotifySync.Services;

/// <summary>
/// Remembers which YouTube videos this app already published to Spotify, so they don't show up
/// as pending again while the podcast RSS feed has not picked up the new episode yet.
/// Stored in %APPDATA%\YTSpotifySync\published.json as { videoId: publishedAtUtc }.
/// </summary>
public class PublishedStore
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "YTSpotifySync", "published.json");

    private readonly object _lock = new();
    private Dictionary<string, DateTime> _published = new();

    public PublishedStore()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                _published = JsonSerializer.Deserialize(File.ReadAllText(FilePath), PublishedJsonContext.Default.DictionaryStringDateTime)
                    ?? new Dictionary<string, DateTime>();
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"Could not read published.json: {ex.Message}");
        }
    }

    public bool Contains(string videoId)
    {
        lock (_lock) return _published.ContainsKey(videoId);
    }

    public void Add(string videoId)
    {
        lock (_lock)
        {
            _published[videoId] = DateTime.UtcNow;
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(_published, PublishedJsonContext.Default.DictionaryStringDateTime));
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(Dictionary<string, DateTime>))]
internal partial class PublishedJsonContext : JsonSerializerContext
{
}
