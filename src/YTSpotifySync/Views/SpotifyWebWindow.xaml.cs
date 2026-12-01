using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics;

namespace YTSpotifySync.Views;

/// <summary>
/// Embedded Spotify for Creators window. The episode wizard has two relevant steps:
///  1. "Enviar"   – only a media file input (#uploadAreaInput) exists.
///  2. "Detalhes" – title (#title-input), description (Slate.js textbox) and the
///                  episode-art image input appear only after a media file was sent.
/// The fill flow therefore uploads the media first, waits for the details step,
/// and only then fills the fields and the episode art.
/// </summary>
public sealed partial class SpotifyWebWindow : Window
{
    private const string MediaInputSelector = "#uploadAreaInput";
    private const string ImageInputSelector = "input[type=\"file\"][accept*=\"image\"]";

    private static readonly TimeSpan DetailsStepTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan CropDialogTimeout = TimeSpan.FromSeconds(20);

    private readonly string _uploadUrl;
    private readonly YTSpotifySync.Models.DownloadTask? _task;
    private bool _isFilling;

    public SpotifyWebWindow(string url, YTSpotifySync.Models.DownloadTask? task = null)
    {
        _uploadUrl = url;
        _task = task;
        this.InitializeComponent();

        AppWindow.Resize(new SizeInt32(1100, 800));

        if (_task != null)
        {
            FillDataBtn.Visibility = Visibility.Visible;
        }

        InitializeWebView(url);
    }

    private void GoHome_Click(object sender, RoutedEventArgs e)
    {
        MyWebView.Source = new Uri("https://creators.spotify.com/");
    }

    private void GoUpload_Click(object sender, RoutedEventArgs e)
    {
        MyWebView.Source = new Uri(_uploadUrl);
    }

    private async void FillData_Click(object sender, RoutedEventArgs e)
    {
        if (_task == null || MyWebView.CoreWebView2 == null || _isFilling) return;

        _isFilling = true;
        FillDataBtn.IsEnabled = false;
        var originalContent = FillDataBtn.Content;

        try
        {
            Logger.Log("FillData_Click invoked.");

            // Step 1: send the media file if the wizard is still on the "Enviar" step.
            bool onDetailsStep = await IsTrueAsync("!!document.getElementById('title-input')");
            if (!onDetailsStep)
            {
                if (string.IsNullOrEmpty(_task.OutputPath) || !File.Exists(_task.OutputPath))
                {
                    Logger.Log($"Media file not found: '{_task.OutputPath}'. Cannot advance past upload step.");
                    FillDataBtn.Content = "Arquivo de vídeo não encontrado";
                    return;
                }

                FillDataBtn.Content = "Enviando vídeo...";
                if (!await SetFileInputAsync(MediaInputSelector, _task.OutputPath))
                {
                    FillDataBtn.Content = "Falha ao enviar vídeo (veja app.log)";
                    return;
                }

                // Step 2: wait for the details step to render.
                FillDataBtn.Content = "Aguardando tela de detalhes...";
                if (!await WaitForAsync("!!document.getElementById('title-input')", DetailsStepTimeout))
                {
                    Logger.Log("Timed out waiting for #title-input after media upload.");
                    FillDataBtn.Content = "Tempo esgotado (veja app.log)";
                    return;
                }
            }

            // Step 3: title + description.
            FillDataBtn.Content = "Preenchendo dados...";
            string result = await MyWebView.CoreWebView2.ExecuteScriptAsync(BuildFillFieldsScript(_task.Video.Title, _task.Video.Description));
            Logger.Log($"Fill fields result: {result}");

            // Step 4: episode art (opens a crop dialog that must be confirmed).
            if (!string.IsNullOrEmpty(_task.ThumbnailPath) && File.Exists(_task.ThumbnailPath))
            {
                FillDataBtn.Content = "Enviando miniatura...";
                if (await SetFileInputAsync(ImageInputSelector, _task.ThumbnailPath))
                {
                    const string findSave = "[...document.querySelectorAll('[role=\"dialog\"] button')].find(b => /^(Salvar|Save)$/i.test(b.innerText.trim()))";
                    if (await WaitForAsync($"!!{findSave}", CropDialogTimeout))
                    {
                        await MyWebView.CoreWebView2.ExecuteScriptAsync($"{findSave}.click()");
                        Logger.Log("Episode art crop dialog confirmed.");
                    }
                    else
                    {
                        Logger.Log("Crop dialog 'Salvar' button not found after setting episode art.");
                    }
                }
            }
            else
            {
                Logger.Log($"No usable ThumbnailPath ('{_task.ThumbnailPath}').");
            }

            FillDataBtn.Content = "Dados preenchidos ✓ revise e clique em Próximo";
            Logger.Log("FillData_Click finished.");
        }
        catch (Exception ex)
        {
            Logger.Log($"FillData_Click failed: {ex}");
            FillDataBtn.Content = "Erro ao preencher (veja app.log)";
        }
        finally
        {
            _isFilling = false;
            FillDataBtn.IsEnabled = true;
            _ = ResetButtonLaterAsync(originalContent);
        }
    }

    private async Task ResetButtonLaterAsync(object originalContent)
    {
        await Task.Delay(TimeSpan.FromSeconds(8));
        if (!_isFilling) FillDataBtn.Content = originalContent;
    }

    /// <summary>
    /// Fills the title (React-controlled input) and the description (Slate.js editor).
    /// Slate ignores synthetic 'paste' ClipboardEvents, but handles a 'beforeinput'
    /// InputEvent of type insertFromPaste, which updates its internal state.
    /// </summary>
    private static string BuildFillFieldsScript(string title, string description)
    {
        var titleJson = JsonSerializer.Serialize(title ?? string.Empty);
        var descJson = JsonSerializer.Serialize(description ?? string.Empty);

        return $$"""
        (function() {
            const logs = [];
            try {
                const titleInput = document.getElementById('title-input') || document.querySelector('input[name="title"]');
                if (titleInput) {
                    const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set;
                    setter.call(titleInput, {{titleJson}});
                    titleInput.dispatchEvent(new Event('input', { bubbles: true }));
                    logs.push('Title set');
                } else { logs.push('Title input not found'); }
            } catch (e) { logs.push('Title error: ' + e.message); }

            try {
                const desc = document.querySelector('div[role="textbox"][name="description"]');
                if (desc) {
                    desc.focus();
                    const range = document.createRange();
                    range.selectNodeContents(desc);
                    const sel = window.getSelection();
                    sel.removeAllRanges();
                    sel.addRange(range);
                    document.dispatchEvent(new Event('selectionchange'));

                    const dt = new DataTransfer();
                    dt.setData('text/plain', {{descJson}});
                    desc.dispatchEvent(new InputEvent('beforeinput', {
                        inputType: 'insertFromPaste', dataTransfer: dt, bubbles: true, cancelable: true
                    }));
                    logs.push('Description inserted');
                } else { logs.push('Description textbox not found'); }
            } catch (e) { logs.push('Description error: ' + e.message); }

            return logs.join(' | ');
        })();
        """;
    }

    /// <summary>Attaches a local file to a file input via the Chrome DevTools Protocol.</summary>
    private async Task<bool> SetFileInputAsync(string selector, string path)
    {
        try
        {
            string evalArgs = JsonSerializer.Serialize(new { expression = $"document.querySelector({JsonSerializer.Serialize(selector)})" });
            string evalResult = await MyWebView.CoreWebView2.CallDevToolsProtocolMethodAsync("Runtime.evaluate", evalArgs);

            using var doc = JsonDocument.Parse(evalResult);
            if (!doc.RootElement.TryGetProperty("result", out var res) || !res.TryGetProperty("objectId", out var objectId))
            {
                Logger.Log($"File input '{selector}' not found. CDP result: {evalResult}");
                return false;
            }

            string setArgs = JsonSerializer.Serialize(new { objectId = objectId.GetString(), files = new[] { path } });
            await MyWebView.CoreWebView2.CallDevToolsProtocolMethodAsync("DOM.setFileInputFiles", setArgs);
            Logger.Log($"Attached '{path}' to '{selector}'.");
            return true;
        }
        catch (Exception ex)
        {
            Logger.Log($"SetFileInputAsync('{selector}') failed: {ex.Message}");
            return false;
        }
    }

    private async Task<bool> IsTrueAsync(string jsBooleanExpression)
    {
        string result = await MyWebView.CoreWebView2.ExecuteScriptAsync(jsBooleanExpression);
        return result == "true";
    }

    private async Task<bool> WaitForAsync(string jsBooleanExpression, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await IsTrueAsync(jsBooleanExpression)) return true;
            await Task.Delay(500);
        }
        return false;
    }

    private async void InitializeWebView(string url)
    {
        try
        {
            await MyWebView.EnsureCoreWebView2Async();
            MyWebView.Source = new Uri(url);
        }
        catch (Exception ex)
        {
            Logger.Log($"WebView2 initialization failed: {ex}");
        }
    }
}
