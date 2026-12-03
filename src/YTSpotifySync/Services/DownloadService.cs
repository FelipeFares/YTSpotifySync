using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using YTSpotifySync.Models;

namespace YTSpotifySync.Services;

public partial class DownloadService
{
    private readonly SettingsService _settingsService;
    private readonly HttpClient _httpClient = new();

    [GeneratedRegex(@"\[download\]\s+(\d+(?:\.\d+)?)%")]
    private static partial Regex DownloadPercentRegex();

    [GeneratedRegex(@"\[(?:download|Merger|ffmpeg)\]\s+(?:Destination:\s+|Merging formats into\s+"")?([^""\r\n]+\.mp4)")]
    private static partial Regex OutputPathRegex();

    public DownloadService(SettingsService settingsService)
    {
        _settingsService = settingsService;
    }

    /// <summary>
    /// Locates the yt-dlp executable from settings or system PATH.
    /// </summary>
    public string ResolveYtDlpPath()
    {
        string configured = _settingsService.YtDlpPath;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (File.Exists(configured))
                return configured;

            if (configured.Equals("yt-dlp", StringComparison.OrdinalIgnoreCase) ||
                configured.Equals("yt-dlp.exe", StringComparison.OrdinalIgnoreCase))
            {
                // Check if in PATH
                string? inPath = FindInPath("yt-dlp.exe");
                if (inPath != null) return inPath;
            }
        }

        // Check common locations
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "Tools", "yt-dlp.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "yt-dlp.exe"),
            Path.Combine(AppContext.BaseDirectory, "yt-dlp.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "yt-dlp", "yt-dlp.exe")
        ];

        foreach (var c in candidates)
        {
            if (File.Exists(c)) return c;
        }

        string? fallback = FindInPath("yt-dlp.exe");
        if (fallback != null) return fallback;

        throw new Exception("yt-dlp.exe não foi encontrado! Baixe o yt-dlp (https://github.com/yt-dlp/yt-dlp/releases) e configure o caminho nas Configurações, ou instale via 'winget install yt-dlp'.");
    }

    private static string? FindInPath(string fileName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv)) return null;

        var paths = pathEnv.Split(Path.PathSeparator);
        foreach (var p in paths)
        {
            try
            {
                var full = Path.Combine(p.Trim(), fileName);
                if (File.Exists(full)) return full;
            }
            catch { }
        }
        return null;
    }

    /// <summary>
    /// Downloads the thumbnail image of a video to the target output directory.
    /// </summary>
    public async Task<string?> DownloadThumbnailAsync(string thumbnailUrl, string outputDir, string videoId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(thumbnailUrl)) return null;

        try
        {
            if (!Directory.Exists(outputDir))
                Directory.CreateDirectory(outputDir);

            string targetFile = Path.Combine(outputDir, $"{videoId}_thumb.jpg");
            var bytes = await _httpClient.GetByteArrayAsync(thumbnailUrl, ct);
            await File.WriteAllBytesAsync(targetFile, bytes, ct);
            await MakeHd16x9Async(targetFile);
            return targetFile;
        }
        catch (Exception ex)
        {
            Logger.Log($"Thumbnail download/convert failed for {videoId}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Spotify only accepts a 16:9 HD video thumbnail. Older YouTube videos only have 4:3 thumbnails
    /// (480x360 / 640x480) with black bars around a 16:9 picture: crop the center 16:9 area and
    /// scale it to 1280x720. Thumbnails that are already 16:9 HD are left as they are.
    /// </summary>
    private static async Task MakeHd16x9Async(string path)
    {
        const uint W = 1280, H = 720;
        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
        Windows.Graphics.Imaging.SoftwareBitmap? pixels;
        uint srcW, srcH;
        using (var input = await file.OpenAsync(Windows.Storage.FileAccessMode.Read))
        {
            var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(input);
            srcW = decoder.PixelWidth;
            srcH = decoder.PixelHeight;
            if (srcW >= W && srcW * 9 == srcH * 16) return;

            // Scale so the image covers 1280x720, then crop the center (BitmapTransform scales first, then crops).
            double scale = Math.Max((double)W / srcW, (double)H / srcH);
            uint scaledW = (uint)Math.Round(srcW * scale), scaledH = (uint)Math.Round(srcH * scale);
            var transform = new Windows.Graphics.Imaging.BitmapTransform
            {
                ScaledWidth = scaledW,
                ScaledHeight = scaledH,
                InterpolationMode = Windows.Graphics.Imaging.BitmapInterpolationMode.Fant,
                Bounds = new Windows.Graphics.Imaging.BitmapBounds { X = (scaledW - W) / 2, Y = (scaledH - H) / 2, Width = W, Height = H },
            };
            pixels = await decoder.GetSoftwareBitmapAsync(
                Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Ignore,
                transform, Windows.Graphics.Imaging.ExifOrientationMode.IgnoreExifOrientation,
                Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage);
        }
        using (pixels)
        using (var output = await file.OpenAsync(Windows.Storage.FileAccessMode.ReadWrite))
        {
            output.Size = 0;
            var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.JpegEncoderId, output);
            encoder.SetSoftwareBitmap(pixels);
            await encoder.FlushAsync();
        }
        Logger.Log($"Thumbnail {Path.GetFileName(path)} converted from {srcW}x{srcH} to {W}x{H}.");
    }

    public async Task EnsureDependenciesAsync(IProgress<string>? statusProgress = null)
    {
        string toolsDir = Path.Combine(AppContext.BaseDirectory, "Tools");
        if (!Directory.Exists(toolsDir)) Directory.CreateDirectory(toolsDir);

        string ytDlpPath = Path.Combine(toolsDir, "yt-dlp.exe");
        if (!File.Exists(ytDlpPath))
        {
            statusProgress?.Report("Baixando yt-dlp.exe...");
            var bytes = await _httpClient.GetByteArrayAsync("https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe");
            await File.WriteAllBytesAsync(ytDlpPath, bytes);
        }

        string ffmpegPath = Path.Combine(toolsDir, "ffmpeg.exe");
        if (!File.Exists(ffmpegPath))
        {
            statusProgress?.Report("Baixando FFmpeg (isso pode demorar alguns minutos)...");
            var zipBytes = await _httpClient.GetByteArrayAsync("https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip");
            
            using var ms = new MemoryStream(zipBytes);
            using var archive = new ZipArchive(ms);
            var ffmpegEntry = archive.Entries.FirstOrDefault(e => e.FullName.EndsWith("ffmpeg.exe", StringComparison.OrdinalIgnoreCase));
            if (ffmpegEntry != null)
            {
                ffmpegEntry.ExtractToFile(ffmpegPath, overwrite: true);
            }
        }
    }

    /// <summary>
    /// Downloads a YouTube video using yt-dlp with real-time percentage progress and cancellation support.
    /// </summary>
    public async Task<string> DownloadVideoAsync(
        VideoItem video,
        string outputDir,
        IProgress<double>? progress = null,
        IProgress<string>? statusProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(outputDir))
        {
            Directory.CreateDirectory(outputDir);
        }

        await EnsureDependenciesAsync(statusProgress);

        string ytDlpPath = ResolveYtDlpPath();
        string toolsDir = Path.Combine(AppContext.BaseDirectory, "Tools");

        // Template ensures file has title and video ID: OutputDir/%(title)s [%(id)s].%(ext)s
        string outputTemplate = Path.Combine(outputDir, "%(title).100s [%(id)s].%(ext)s");
        string args = $"--ffmpeg-location \"{toolsDir}\" -f \"bestvideo[ext=mp4]+bestaudio[ext=m4a]/best[ext=mp4]/best\" --merge-output-format mp4 --newline --no-playlist -o \"{outputTemplate}\" \"https://www.youtube.com/watch?v={video.VideoId}\"";

        var startInfo = new ProcessStartInfo
        {
            FileName = ytDlpPath,
            Arguments = args,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var process = new Process { StartInfo = startInfo };
        string detectedOutputPath = string.Empty;
        var tcs = new TaskCompletionSource<int>();

        process.OutputDataReceived += (s, e) =>
        {
            if (string.IsNullOrEmpty(e.Data)) return;

            string line = e.Data;
            statusProgress?.Report(line);

            // Match percentage
            var matchPercent = DownloadPercentRegex().Match(line);
            if (matchPercent.Success && double.TryParse(matchPercent.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double pct))
            {
                progress?.Report(pct);
            }

            // Detect target filename
            var matchFile = OutputPathRegex().Match(line);
            if (matchFile.Success)
            {
                detectedOutputPath = matchFile.Groups[1].Value.Trim().Trim('"');
            }
        };

        var errorMessages = new System.Collections.Generic.List<string>();

        process.ErrorDataReceived += (s, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                statusProgress?.Report(e.Data);
                errorMessages.Add(e.Data);
            }
        };

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("Não foi possível iniciar o processo yt-dlp.");
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var reg = cancellationToken.Register(() =>
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch { }
            });

            await process.WaitForExitAsync(cancellationToken);

            if (process.ExitCode != 0 && !cancellationToken.IsCancellationRequested)
            {
                string fullError = string.Join(Environment.NewLine, errorMessages);
                if (string.IsNullOrWhiteSpace(fullError))
                {
                    fullError = "Nenhuma mensagem de erro detalhada foi capturada.";
                }
                throw new Exception($"yt-dlp finalizou com erro (Código: {process.ExitCode}):\n{fullError}");
            }

            // Find downloaded file if not detected directly from stdout
            if (string.IsNullOrEmpty(detectedOutputPath) || !File.Exists(detectedOutputPath))
            {
                var files = Directory.GetFiles(outputDir, $"*[{video.VideoId}]*.mp4");
                if (files.Length > 0)
                {
                    detectedOutputPath = files[0];
                }
            }

            progress?.Report(100.0);
            return detectedOutputPath;
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch { }
            throw;
        }
    }
}
