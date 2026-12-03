using FlaUI.Core;
using FlaUI.UIA3;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Capturing;
using System;
using System.IO;
using System.Threading;
using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace YTSpotifySync.E2ETests
{
    /// <summary>
    /// Starts the app unconfigured (settings moved aside and restored afterwards, so a developer's
    /// real settings survive the run) and drives settings → sync screen.
    /// </summary>
    public class WorkflowTests : IDisposable
    {
        private static readonly string UserSettingsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "YTSpotifySync", "settings.json");
        private static readonly string UserSettingsBackup = UserSettingsPath + ".e2e-backup";

        private readonly FlaUI.Core.Application _app;
        private readonly UIA3Automation _automation;
        private readonly Window _mainWindow;
        private readonly string _artifactsDir;
        private readonly ITestOutputHelper _output;
        private readonly string _outputSettingsPath;
        private readonly string _outputSettingsBackup;

        public WorkflowTests(ITestOutputHelper output)
        {
            _output = output;
            _automation = new UIA3Automation();

            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string config = baseDir.Contains("\\Release\\") ? "Release" : "Debug";
            string exePath = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "YTSpotifySync", "bin", config, "net10.0-windows10.0.26100.0", "win-x64", "YTSpotifySync.exe"));
            if (!File.Exists(exePath))
            {
                exePath = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "YTSpotifySync", "bin", config, "net10.0-windows10.0.26100.0", "win-x64", "YTSpotifySync.exe"));
            }

            _artifactsDir = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "..", "TestArtifacts"));
            Directory.CreateDirectory(_artifactsDir);

            foreach (var p in Process.GetProcessesByName("YTSpotifySync"))
            {
                try { p.Kill(); p.WaitForExit(1000); } catch { }
            }

            // Move settings aside so the app starts unconfigured; restored in Dispose.
            _outputSettingsPath = Path.Combine(Path.GetDirectoryName(exePath) ?? "", "appsettings.json");
            _outputSettingsBackup = _outputSettingsPath + ".e2e-backup";
            MoveAside(_outputSettingsPath, _outputSettingsBackup);
            MoveAside(UserSettingsPath, UserSettingsBackup);

            var psi = new ProcessStartInfo(exePath) { WorkingDirectory = Path.GetDirectoryName(exePath) ?? "" };
            Process.Start(psi);

            // Wait (up to 30 s) for the app process and its main window instead of a fixed sleep.
            Window? window = null;
            FlaUI.Core.Application? app = null;
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (window == null && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(500);
                var processes = Process.GetProcessesByName("YTSpotifySync");
                if (processes.Length == 0) continue;
                app ??= FlaUI.Core.Application.Attach(processes[0]);
                var windows = app.GetAllTopLevelWindows(_automation);
                if (windows.Length > 0) window = windows[0];
            }
            _app = app ?? throw new Exception("YTSpotifySync process not found.");
            _mainWindow = window ?? throw new Exception("Window not found");
            Thread.Sleep(2000); // let the first page render
        }

        [Fact]
        public void Test_1_UnconfiguredAppOpensSettings()
        {
            var ytKey = _mainWindow.FindFirstDescendant(cf => cf.ByAutomationId("YoutubeApiKeyTextBox"));
            Assert.NotNull(ytKey);
            CaptureScreenshot("1_SettingsOnFirstRun");
        }

        [Fact]
        public void Test_2_SettingsCanBeSaved()
        {
            var ytKey = _mainWindow.FindFirstDescendant(cf => cf.ByAutomationId("YoutubeApiKeyTextBox"))?.AsTextBox();
            Assert.NotNull(ytKey);
            ytKey.Text = "TEST_YOUTUBE_KEY";

            var spotifyRss = _mainWindow.FindFirstDescendant(cf => cf.ByAutomationId("SpotifyRssUrlTextBox"))?.AsTextBox();
            Assert.NotNull(spotifyRss);
            spotifyRss.Text = "https://anchor.fm/s/test/podcast/rss";

            var saveBtn = _mainWindow.FindFirstDescendant(cf => cf.ByAutomationId("SaveSettingsButton"))?.AsButton();
            Assert.NotNull(saveBtn);

            CaptureScreenshot("2_SettingsFilled");
            saveBtn.Invoke();
            Thread.Sleep(500);
            CaptureScreenshot("3_SettingsSaved");
        }

        [Fact]
        public void Test_3_BackToSyncScreen()
        {
            var backBtn = _mainWindow.FindFirstDescendant(cf => cf.ByAutomationId("BackToSyncButton"))?.AsButton();
            Assert.NotNull(backBtn);
            backBtn.Invoke();
            Thread.Sleep(1500);

            var refreshBtn = _mainWindow.FindFirstDescendant(cf => cf.ByAutomationId("RefreshButton"));
            Assert.NotNull(refreshBtn);
            CaptureScreenshot("4_SyncScreen");
        }

        private static void MoveAside(string path, string backup)
        {
            if (File.Exists(backup)) return; // a previous run crashed: keep the original backup
            if (File.Exists(path)) File.Move(path, backup);
        }

        private static void Restore(string path, string backup)
        {
            if (!File.Exists(backup)) return;
            if (File.Exists(path)) File.Delete(path);
            File.Move(backup, path);
        }

        private void CaptureScreenshot(string name)
        {
            if (_mainWindow != null)
            {
                try { _mainWindow.Focus(); } catch { }
                Thread.Sleep(500);
                var image = Capture.Element(_mainWindow);
                string path = Path.Combine(_artifactsDir, $"{name}.png");
                image.ToFile(path);
                _output.WriteLine($"Screenshot saved to {path}");
            }
        }

        public void Dispose()
        {
            _app?.Close();
            _app?.Dispose();
            _automation?.Dispose();
            Thread.Sleep(500);
            Restore(UserSettingsPath, UserSettingsBackup);
            Restore(_outputSettingsPath, _outputSettingsBackup);
        }
    }
}
