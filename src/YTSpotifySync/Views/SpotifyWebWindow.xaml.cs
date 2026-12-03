using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using YTSpotifySync.Models;

namespace YTSpotifySync.Views;

/// <summary>
/// Embedded Spotify for Creators window that publishes one video end to end:
///  1. "Enviar"    – send the MP4 to the media input (#uploadAreaInput).
///  2. "Detalhes"  – title (#title-input), description (Slate.js textbox) and the 16:9 thumbnail.
///  3. "Revisar"   – schedule the publish date to the YouTube date/time and click publish.
/// All selectors are locale independent (ids, form ids, test ids, react-dates classes),
/// because the page language depends on the Spotify account.
/// The login session is kept by WebView2, so the user signs in only once.
/// </summary>
public sealed partial class SpotifyWebWindow : Window
{
    private const string MediaInputSelector = "#uploadAreaInput:not([accept*=\"image\"])";
    // On the details step Spotify reuses id="uploadAreaInput" for the 16:9 "Thumbnails" input.
    private const string VideoThumbnailInputSelector = "input#uploadAreaInput[accept*=\"image\"]";
    private const string CustomThumbnailPreviewJs = "!!document.querySelector('[role=\"radiogroup\"] img[src^=\"data:\"]')";
    private const string NextButton = "button[type=\"submit\"][form=\"details-form\"]";
    private const string PublishButton = "button[type=\"submit\"][form=\"review-form\"]";
    private const string OnDetailsJs = "!!document.getElementById('title-input')";
    private const string OnReviewJs = "!!document.getElementById('publish-date-schedule')";

    private readonly string _wizardUrl;

    /// <summary>True when the custom 16:9 thumbnail was accepted by the page.</summary>
    public bool ThumbnailAdded { get; private set; }
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource<bool> _closed = new();

    public SpotifyWebWindow(string showId)
    {
        _wizardUrl = $"https://creators.spotify.com/pod/show/{showId}/episode/wizard";
        InitializeComponent();
        AppWindow.Resize(new SizeInt32(1200, 900));
        Closed += (_, _) => { _cts.Cancel(); _closed.TrySetResult(true); };
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _cts.Cancel();
        Close();
    }

    private void SetStatus(string text, IProgress<string>? progress)
    {
        StatusText.Text = text;
        progress?.Report(text);
        Logger.Log($"[Upload] {text}");
    }

    /// <summary>
    /// Runs the whole upload. Returns null on success, or an error message.
    /// The window closes itself on success and stays open on failure so the user can see why.
    /// </summary>
    public async Task<string?> PublishAsync(VideoItem video, string mediaPath, string? thumbnailPath, IProgress<string>? progress)
    {
        var ct = _cts.Token;
        try
        {
            await MyWebView.EnsureCoreWebView2Async();
            MyWebView.Source = new Uri(_wizardUrl);

            // 1. Wait for the upload step (or for the user to sign in).
            SetStatus("Abrindo o Spotify for Creators...", progress);
            bool loginShown = false;
            while (!await IsTrueAsync($"!!document.querySelector({Js(MediaInputSelector)}) || {OnDetailsJs}"))
            {
                ct.ThrowIfCancellationRequested();
                string host = MyWebView.Source?.Host ?? string.Empty;
                if (!host.StartsWith("creators.", StringComparison.OrdinalIgnoreCase))
                {
                    if (!loginShown) SetStatus("Faça login no Spotify nesta janela. O envio continua sozinho depois do login.", progress);
                    loginShown = true;
                }
                else if (loginShown && !(MyWebView.Source?.AbsolutePath.Contains("/episode/wizard") ?? false))
                {
                    MyWebView.Source = new Uri(_wizardUrl); // back to the wizard after login
                    loginShown = false;
                    await Task.Delay(3000, ct);
                }
                await Task.Delay(1000, ct);
            }

            // 2. Media upload.
            if (!await IsTrueAsync(OnDetailsJs))
            {
                SetStatus("Enviando o vídeo para o Spotify...", progress);
                if (!await SetFileInputAsync(MediaInputSelector, mediaPath))
                    return "Não foi possível anexar o vídeo na página do Spotify.";
                if (!await WaitForAsync(OnDetailsJs, TimeSpan.FromMinutes(10), ct))
                    return "O Spotify não abriu a etapa de detalhes depois do envio do vídeo.";
            }

            // 3. Details: title, description, 16:9 thumbnail.
            SetStatus("Preenchendo título e descrição...", progress);
            string fill = await MyWebView.CoreWebView2.ExecuteScriptAsync(BuildFillFieldsScript(Truncate(video.Title, 200), Truncate(video.Description, 4000)));
            Logger.Log($"[Upload] Fill fields result: {fill}");
            if (!fill.Contains("Title set") || !fill.Contains("Description inserted"))
                return $"Não consegui preencher título/descrição: {fill}";

            if (!string.IsNullOrEmpty(thumbnailPath) && File.Exists(thumbnailPath))
            {
                SetStatus("Colocando a miniatura 16:9...", progress);
                string thumbInputJs = $"!!document.querySelector({Js(VideoThumbnailInputSelector)})";
                await WaitForAsync($"{thumbInputJs} || {CustomThumbnailPreviewJs}", TimeSpan.FromSeconds(60), ct);
                if (!await IsTrueAsync(CustomThumbnailPreviewJs) && await IsTrueAsync(thumbInputJs))
                {
                    await SetFileInputAsync(VideoThumbnailInputSelector, thumbnailPath);
                    bool added = await WaitForAsync(CustomThumbnailPreviewJs, TimeSpan.FromSeconds(15), ct);
                    Logger.Log(added ? "[Upload] Custom 16:9 thumbnail added." : "[Upload] Thumbnail preview did not appear.");
                }
                ThumbnailAdded = await IsTrueAsync(CustomThumbnailPreviewJs);
            }

            // 4. Next → review step. Next may stay disabled while the video is still uploading.
            SetStatus("Aguardando o envio do vídeo terminar...", progress);
            var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(120);
            while (!await IsTrueAsync(OnReviewJs))
            {
                ct.ThrowIfCancellationRequested();
                if (DateTime.UtcNow > deadline) return "Tempo esgotado esperando o Spotify liberar o botão Próximo.";
                await ClickIfEnabledAsync(NextButton);
                await Task.Delay(3000, ct);
            }

            // 5. Publish date = YouTube date, in local time (the page uses the computer's time zone).
            DateTime local = video.PublishedAt.ToLocalTime();
            SetStatus($"Definindo a data de publicação: {local:dd/MM/yyyy HH:mm}...", progress);
            string dateResult = await RunAsyncScriptAsync(
                $"({SetPublishDateJs})({local.Year}, {local.Month}, {local.Day}, {local.Hour}, {local.Minute})",
                TimeSpan.FromMinutes(5), ct);
            Logger.Log($"[Upload] Set publish date result: {dateResult}");
            if (!dateResult.StartsWith("OK"))
                return $"Não consegui definir a data de publicação: {dateResult}";
            if (!await VerifyPublishDateAsync(local))
                return "A data de publicação na página não confere com a data do YouTube. Nada foi publicado.";

            // Test-only: YTSS_DRY_RUN=1 stops here, leaving an unpublished draft with the date already set.
            if (Environment.GetEnvironmentVariable("YTSS_DRY_RUN") == "1")
            {
                SetStatus($"DRY RUN: tudo pronto com a data {local:dd/MM/yyyy HH:mm}; não publiquei.", progress);
                return "DRY RUN: parou antes de publicar.";
            }

            // 6. Publish. The button may stay disabled while Spotify processes the media.
            SetStatus("Publicando...", progress);
            deadline = DateTime.UtcNow + TimeSpan.FromMinutes(120);
            while (!await ClickIfEnabledAsync(PublishButton))
            {
                ct.ThrowIfCancellationRequested();
                if (DateTime.UtcNow > deadline) return "Tempo esgotado esperando o Spotify liberar o botão de publicar.";
                await Task.Delay(3000, ct);
            }

            // 7. Success = the page leaves the wizard.
            if (!await WaitForAsync("!location.pathname.includes('/wizard')", TimeSpan.FromMinutes(3), ct))
            {
                string pageText = await MyWebView.CoreWebView2.ExecuteScriptAsync("document.body.innerText.slice(0, 400)");
                Logger.Log($"[Upload] Still on wizard after publish click. Page: {pageText}");
                return "Cliquei em publicar, mas o Spotify não confirmou. Confira a janela.";
            }

            SetStatus("Publicado!", progress);
            Logger.Log($"[Upload] Published '{video.Title}' with date {local:yyyy-MM-dd HH:mm}. Now at {MyWebView.Source}");
            Close();
            return null;
        }
        catch (OperationCanceledException)
        {
            return "Envio cancelado.";
        }
        catch (Exception ex)
        {
            Logger.Log($"[Upload] Failed: {ex}");
            return $"Erro: {ex.Message}";
        }
        finally
        {
            BusyRing.IsActive = false;
            CancelBtn.Content = "Fechar";
        }
    }

    /// <summary>Checks the date button and the hour/minute pickers show the requested values.</summary>
    private async Task<bool> VerifyPublishDateAsync(DateTime local)
    {
        string js = $$"""
        (function() {
            const btn = [...document.querySelectorAll('button')].map(b => b.innerText.trim())
                .find(t => /^\d{1,4}[\/.\-]\d{1,2}[\/.\-]\d{1,4}$/.test(t)) || '';
            const parts = btn.split(/[\/.\-]/).map(Number).sort((a, b) => a - b).join(',');
            const h = document.querySelector('[data-testid="hour-picker"]')?.value;
            const m = document.querySelector('[data-testid="minute-picker"]')?.value;
            const ampm = document.querySelector('[data-testid="meridiem-picker"]')?.value || '';
            return JSON.stringify({ parts, h, m, ampm, btn });
        })();
        """;
        string raw = await MyWebView.CoreWebView2.ExecuteScriptAsync(js);
        string json = JsonSerializer.Deserialize<string>(raw) ?? "{}";
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        int[] expected = { local.Day, local.Month, local.Year };
        Array.Sort(expected);
        bool ok = root.GetProperty("parts").GetString() == string.Join(",", expected)
                  && int.TryParse(root.GetProperty("h").GetString(), out int h)
                  && To24h(h, root.GetProperty("ampm").GetString()) == local.Hour
                  && int.TryParse(root.GetProperty("m").GetString(), out int m) && m == local.Minute;
        Logger.Log($"[Upload] Publish date on page: {json} → {(ok ? "matches" : "MISMATCH")} {local:dd/MM/yyyy HH:mm}");
        return ok;
    }

    /// <summary>Converts the page's hour to 24h; ampm is empty when the page uses a 24-hour picker.</summary>
    private static int To24h(int hour, string? ampm) => ampm?.ToUpperInvariant() switch
    {
        "AM" => hour % 12,
        "PM" => hour % 12 + 12,
        _ => hour,
    };

    /// <summary>Waits until the window is closed by the user (used after a failure).</summary>
    public Task WaitClosedAsync() => _closed.Task;

    private static string Truncate(string? s, int max) =>
        string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= max ? s : s[..max]);

    private static string Js(string s) => JsonSerializer.Serialize(s);

    private async Task<bool> ClickIfEnabledAsync(string selector) =>
        await IsTrueAsync($"(function(){{ const b = document.querySelector({Js(selector)}); if (!b || b.disabled || b.getAttribute('aria-disabled') === 'true') return false; b.click(); return true; }})()");

    /// <summary>Runs an async JS expression and polls for its result (ExecuteScriptAsync does not await promises).</summary>
    private async Task<string> RunAsyncScriptAsync(string promiseExpression, TimeSpan timeout, CancellationToken ct)
    {
        await MyWebView.CoreWebView2.ExecuteScriptAsync(
            $"window.__ytss = null; Promise.resolve({promiseExpression}).then(r => window.__ytss = String(r), e => window.__ytss = 'ERR: ' + e);");
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            string raw = await MyWebView.CoreWebView2.ExecuteScriptAsync("window.__ytss");
            if (raw != "null") return JsonSerializer.Deserialize<string>(raw) ?? string.Empty;
            await Task.Delay(500, ct);
        }
        return "ERR: timeout";
    }

    /// <summary>
    /// Fills the title (React-controlled input) and the description (Slate.js editor).
    /// Slate ignores synthetic 'paste' ClipboardEvents, but handles a 'beforeinput'
    /// InputEvent of type insertFromPaste, which updates its internal state.
    /// </summary>
    private static string BuildFillFieldsScript(string title, string description)
    {
        var titleJson = Js(title);
        var descJson = Js(description);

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
                    dt.setData('text/plain', {{descJson}} || ' ');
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

    /// <summary>
    /// Selects "Schedule" on the review step and picks the date and time in Spotify's react-dates
    /// calendar. Months are read from the visible caption using Intl month names, and each
    /// navigation click waits for the month to change (clicks during the animation are ignored).
    /// Arguments: (year, month 1-12, day, hour, minute) in local time.
    /// </summary>
    private const string SetPublishDateJs = """
    async (y, m, d, hh, mm) => {
      const sleep = ms => new Promise(r => setTimeout(r, ms));
      const schedule = document.getElementById('publish-date-schedule');
      if (!schedule) return 'ERR: schedule radio not found';
      if (!schedule.checked) {
        (document.querySelector('label[for="publish-date-schedule"]') || schedule).click();
        await sleep(600);
      }
      const visible = () => [...document.querySelectorAll('.CalendarMonth[data-visible="true"]')];
      const rightMonth = () => visible().at(-1);
      const lang = document.documentElement.lang || navigator.language;
      const monthNames = [lang, 'en', 'pt-BR'].map(l => Array.from({ length: 12 },
        (_, i) => new Intl.DateTimeFormat(l, { month: 'long' }).format(new Date(2000, i, 1)).toLowerCase()));
      const shownIndex = () => {
        const caption = (rightMonth()?.querySelector('.CalendarMonth_caption')?.innerText || '').toLowerCase();
        const year = +(caption.match(/\d{4}/) || [])[0];
        if (!year) return null;
        for (const names of monthNames) {
          const idx = names.findIndex(n => caption.includes(n));
          if (idx >= 0) return year * 12 + idx;
        }
        return null;
      };
      if (!rightMonth()) {
        const dateBtn = [...document.querySelectorAll('button')].find(b => /\d{1,4}[\/.\-]\d{1,2}[\/.\-]\d{1,4}/.test(b.innerText));
        if (!dateBtn) return 'ERR: date button not found';
        dateBtn.click();
        for (let i = 0; i < 40 && !rightMonth(); i++) await sleep(50);
        if (!rightMonth()) return 'ERR: calendar did not open';
      }
      const target = y * 12 + (m - 1);
      const nav = idx => document.querySelectorAll('.DayPickerNavigation_button')[idx];
      for (let guard = 0; guard < 1200; guard++) {
        const shown = shownIndex();
        if (shown === null) return 'ERR: could not read calendar month';
        if (shown === target) break;
        const before = shown;
        nav(shown > target ? 0 : 1).click();
        for (let i = 0; i < 40 && shownIndex() === before; i++) await sleep(50);
        await sleep(350);
      }
      if (shownIndex() !== target) return 'ERR: could not reach target month';
      const cell = [...rightMonth().querySelectorAll('td.CalendarDay')]
        .find(td => td.innerText.trim() === String(d) && !/outside|blocked/.test(td.className));
      if (!cell) return 'ERR: day cell not found';
      cell.click();
      await sleep(500);
      const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set;
      const missing = [];
      // English UI: 12-hour picker plus an AM/PM select.
      const meridiem = document.querySelector('[data-testid="meridiem-picker"]');
      if (meridiem) {
        const selectSetter = Object.getOwnPropertyDescriptor(HTMLSelectElement.prototype, 'value').set;
        selectSetter.call(meridiem, hh >= 12 ? 'PM' : 'AM');
        meridiem.dispatchEvent(new Event('input', { bubbles: true }));
        meridiem.dispatchEvent(new Event('change', { bubbles: true }));
        await sleep(200);
      }
      const hourValue = meridiem ? (hh % 12 || 12) : hh;
      for (const [id, val] of [['hour-picker', hourValue], ['minute-picker', mm]]) {
        const input = document.querySelector(`[data-testid="${id}"]`);
        if (!input) { missing.push(id); continue; }
        input.focus();
        setter.call(input, String(val).padStart(2, '0'));
        input.dispatchEvent(new Event('input', { bubbles: true }));
        input.dispatchEvent(new Event('change', { bubbles: true }));
        input.blur();
        input.dispatchEvent(new Event('focusout', { bubbles: true }));
      }
      await sleep(300);
      let box = document.querySelector('[data-testid="hour-picker"]');
      for (let i = 0; i < 4 && box; i++) box = box.parentElement;
      const controls = box ? [...box.querySelectorAll('input,select,button,[role]')].map(e =>
        [e.tagName, e.type, e.getAttribute('role'), e.dataset.testid, e.getAttribute('aria-label'), e.value,
         (e.innerText || '').trim().slice(0, 15), e.tagName === 'SELECT' ? [...e.options].map(o => o.value).join('/') : ''].join(':')).join(' ; ') : '';
      return missing.length ? 'ERR: missing ' + missing.join(',') : 'OK ' + cell.getAttribute('aria-label') + ' | controls: ' + controls;
    }
    """;

    /// <summary>Attaches a local file to a file input via the Chrome DevTools Protocol.</summary>
    private async Task<bool> SetFileInputAsync(string selector, string path)
    {
        try
        {
            string evalArgs = JsonSerializer.Serialize(new { expression = $"document.querySelector({Js(selector)})" });
            string evalResult = await MyWebView.CoreWebView2.CallDevToolsProtocolMethodAsync("Runtime.evaluate", evalArgs);

            using var doc = JsonDocument.Parse(evalResult);
            if (!doc.RootElement.TryGetProperty("result", out var res) || !res.TryGetProperty("objectId", out var objectId))
            {
                Logger.Log($"[Upload] File input '{selector}' not found. CDP result: {evalResult}");
                return false;
            }

            string setArgs = JsonSerializer.Serialize(new { objectId = objectId.GetString(), files = new[] { path } });
            await MyWebView.CoreWebView2.CallDevToolsProtocolMethodAsync("DOM.setFileInputFiles", setArgs);
            Logger.Log($"[Upload] Attached '{path}' to '{selector}'.");
            return true;
        }
        catch (Exception ex)
        {
            Logger.Log($"[Upload] SetFileInputAsync('{selector}') failed: {ex.Message}");
            return false;
        }
    }

    private async Task<bool> IsTrueAsync(string jsBooleanExpression)
    {
        try
        {
            return await MyWebView.CoreWebView2.ExecuteScriptAsync(jsBooleanExpression) == "true";
        }
        catch
        {
            return false; // page navigating
        }
    }

    private async Task<bool> WaitForAsync(string jsBooleanExpression, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (await IsTrueAsync(jsBooleanExpression)) return true;
            await Task.Delay(500, ct);
        }
        return false;
    }
}
