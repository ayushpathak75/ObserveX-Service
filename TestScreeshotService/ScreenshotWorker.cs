using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO.Enumeration;
using System.Linq;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Windows.Forms; // for SystemInformation.VirtualScreen
using System.Text;
using System.Threading.Tasks;

namespace TestScreeshotService;

public class ScreenshotWorker : BackgroundService
{
    private readonly ILogger<ScreenshotWorker> _logger;
    private readonly IConfiguration _config;
    private readonly string _folder;
    private readonly TimeSpan _interval;

    // State tracking
    private HashSet<string> _lastDrives = new();
    private HashSet<string> _lastVisibleApps = new();
    private string _lastActiveWindow = string.Empty;
    private DateTime _lastAppCheck = DateTime.MinValue;

    public ScreenshotWorker(ILogger<ScreenshotWorker> logger, IConfiguration config)
    {
        _logger = logger;
        _config = config;

        _folder = _config["ScreenshotFolder"] ??
                  Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                      "ScreenshotApp", "Screenshots");
        Directory.CreateDirectory(_folder);

        var secs = int.TryParse(_config["IntervalSeconds"], out var s) ? s : 5;
        _interval = TimeSpan.FromSeconds(Math.Max(1, secs));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("🟢 Monitoring started | Interval: {Seconds}s | Folder: {Folder}",
            _interval.TotalSeconds, _folder);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                CaptureScreenshotWithTimestamp();
                DetectDriveChanges();

                // Application + window checks every 10 seconds
                if ((DateTime.Now - _lastAppCheck).TotalSeconds >= 10)
                {
                    DetectVisibleApplications();
                    DetectActiveWindowChange();
                    _lastAppCheck = DateTime.Now;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error in main loop");
            }

            await Task.Delay(_interval, stoppingToken);
        }

        _logger.LogInformation("🔴 Monitoring stopped");
    }

    // ======================
    // SCREENSHOT CAPTURE
    // ======================
    private void CaptureScreenshotWithTimestamp()
    {
        try
        {
            var bounds = GetVirtualScreenBounds();
            var filename = Path.Combine(_folder, $"screenshot_{DateTime.Now:yyyyMMdd_HHmmss}.png");

            using var bmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);

                // timestamp watermark
                var ts = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                using var font = new Font("Segoe UI", 16, FontStyle.Bold);
                using var brush = new SolidBrush(Color.FromArgb(200, Color.Yellow));
                g.DrawString(ts, font, brush, new PointF(20, 20));
            }

            bmp.Save(filename, ImageFormat.Png);
        }
        catch
        {
            // No log spam for screenshot errors
        }
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private Rectangle GetVirtualScreenBounds()
    {
        int left = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int top = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int width = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int height = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        return new Rectangle(left, top, width, height);
    }

    // ======================
    // USB DRIVE DETECTION
    // ======================
    private void DetectDriveChanges()
    {
        try
        {
            var currentDrives = DriveInfo.GetDrives()
                .Where(d => d.IsReady && (d.DriveType == DriveType.Removable || d.DriveType == DriveType.Fixed))
                .Select(d => d.Name)
                .ToHashSet();

            foreach (var added in currentDrives.Except(_lastDrives))
            {
                try
                {
                    var d = new DriveInfo(added);
                    _logger.LogInformation("💽 USB storage connected: {Label} ({Letter}), {Size} GB, {Format}",
                        string.IsNullOrWhiteSpace(d.VolumeLabel) ? "Unnamed" : d.VolumeLabel,
                        d.Name,
                        Math.Round(d.TotalSize / (1024.0 * 1024 * 1024), 1),
                        d.DriveFormat);
                }
                catch { }
            }

            foreach (var removed in _lastDrives.Except(currentDrives))
            {
                _logger.LogInformation("💽 USB storage removed: {Letter}", removed);
            }

            _lastDrives = currentDrives;
        }
        catch (Exception ex)
        {
            _logger.LogError("Drive detection failed: {Message}", ex.Message);
        }
    }

    // ======================
    // APPLICATION DETECTION
    // ======================
    private void DetectVisibleApplications()
    {
        try
        {
            var visibleApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (p.MainWindowHandle == IntPtr.Zero) continue;
                    if (string.IsNullOrWhiteSpace(p.MainWindowTitle)) continue;

                    var name = p.ProcessName.ToLowerInvariant();
                    if (name is "textinputhost" or "applicationframehost" or "explorer" or "systemsettings")
                        continue;

                    visibleApps.Add(name);
                }
                catch { }
            }

            foreach (var opened in visibleApps.Except(_lastVisibleApps))
            {
                _logger.LogInformation("🪟 Application opened: {App}", GetFriendlyAppName(opened));
            }

            foreach (var closed in _lastVisibleApps.Except(visibleApps))
            {
                _logger.LogInformation("🪟 Application closed: {App}", GetFriendlyAppName(closed));
            }

            _lastVisibleApps = visibleApps;
        }
        catch (Exception ex)
        {
            _logger.LogError("Application detection failed: {Message}", ex.Message);
        }
    }

    private string GetFriendlyAppName(string processName)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["chrome"] = "Google Chrome",
            ["brave"] = "Brave Browser",
            ["msedge"] = "Microsoft Edge",
            ["firefox"] = "Mozilla Firefox",
            ["devenv"] = "Visual Studio",
            ["notepad"] = "Notepad",
            ["word"] = "Microsoft Word",
            ["excel"] = "Microsoft Excel",
            ["powerpnt"] = "Microsoft PowerPoint",
            ["spotify"] = "Spotify",
            ["discord"] = "Discord",
            ["teams"] = "Microsoft Teams",
            ["vlc"] = "VLC Media Player"
        };

        return map.TryGetValue(processName, out var friendly) ? friendly : processName;
    }

    // ======================
    // ACTIVE WINDOW TRACKING
    // ======================
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);

    private string GetActiveWindowTitle()
    {
        const int nChars = 512;
        var Buff = new StringBuilder(nChars);
        IntPtr handle = GetForegroundWindow();
        return GetWindowText(handle, Buff, nChars) > 0 ? Buff.ToString() : string.Empty;
    }

    private void DetectActiveWindowChange()
    {
        try
        {
            var title = GetActiveWindowTitle();
            if (!string.IsNullOrWhiteSpace(title) && title != _lastActiveWindow)
            {
                _lastActiveWindow = title;
                _logger.LogInformation("🪟 Active window changed: {Title}", title);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError("Active window detection failed: {Message}", ex.Message);
        }
    }
}

//public class ScreenshotWorker : BackgroundService
//{
//    private readonly ILogger<ScreenshotWorker> _logger;
//    private readonly IConfiguration _config;
//    private readonly string _folder;
//    private readonly TimeSpan _interval;

//    // For change detection
//    private HashSet<string> _lastDrives = new();
//    private HashSet<string> _lastProcesses = new();
//    private HashSet<string> _lastServices = new();
//    private DateTime _lastProcessCheck = DateTime.MinValue;

//    public ScreenshotWorker(ILogger<ScreenshotWorker> logger, IConfiguration config)
//    {
//        _logger = logger;
//        _config = config;
//        _folder = _config["ScreenshotFolder"] ??
//                  Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
//                      "ScreenshotApp", "Screenshots");
//        Directory.CreateDirectory(_folder);

//        var secs = int.TryParse(_config["IntervalSeconds"], out var s) ? s : 5;
//        _interval = TimeSpan.FromSeconds(Math.Max(1, secs));
//    }

//    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
//    {
//        _logger.LogInformation("📸 Screenshot service started. Interval: {Seconds}s | Folder: {Folder}",
//            _interval.TotalSeconds, _folder);

//        while (!stoppingToken.IsCancellationRequested)
//        {
//            try
//            {
//                // 1️⃣ Capture screenshot silently
//                CaptureScreenshotWithTimestamp();

//                // 2️⃣ Detect USB / external drives
//                DetectDriveChanges();

//                // 3️⃣ Detect process & service changes (every 30 seconds)
//                if ((DateTime.Now - _lastProcessCheck).TotalSeconds >= 30)
//                {
//                    DetectProcessAndServiceChanges();
//                    _lastProcessCheck = DateTime.Now;
//                }
//            }
//            catch (Exception ex)
//            {
//                _logger.LogError(ex, "Unexpected error during worker execution.");
//            }

//            await Task.Delay(_interval, stoppingToken);
//        }

//        _logger.LogInformation("🛑 Screenshot service stopped.");
//    }


//    // SCREENSHOT CAPTURE
//    // ======================
//    private void CaptureScreenshotWithTimestamp()
//    {
//        try
//        {
//            var bounds = GetVirtualScreenBounds();
//            var filename = Path.Combine(_folder, $"screenshot_{DateTime.Now:yyyyMMdd_HHmmss}.png");

//            using var bmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
//            using (var g = Graphics.FromImage(bmp))
//            {
//                g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);

//                // Add timestamp watermark
//                var timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
//                using var font = new Font("Segoe UI", 16, FontStyle.Bold);
//                using var brush = new SolidBrush(Color.FromArgb(200, Color.Yellow));
//                g.DrawString(timestamp, font, brush, new PointF(20, 20));
//            }

//            bmp.Save(filename, ImageFormat.Png);
//        }
//        catch (Exception ex)
//        {
//            _logger.LogWarning("Screenshot capture failed: {Message}", ex.Message);
//        }
//    }


//    private Rectangle GetVirtualScreenBounds()
//    {
//        int left = SystemInformation.VirtualScreen.Left;
//        int top = SystemInformation.VirtualScreen.Top;
//        int width = SystemInformation.VirtualScreen.Width;
//        int height = SystemInformation.VirtualScreen.Height;
//        return new Rectangle(left, top, width, height);
//    }
//    // DRIVE DETECTION
//    // ======================
//    private void DetectDriveChanges()
//    {
//        try
//        {
//            var currentDrives = DriveInfo.GetDrives()
//                .Where(d => d.IsReady && (d.DriveType == DriveType.Removable || d.DriveType == DriveType.Fixed))
//                .Select(d => d.Name)
//                .ToHashSet();

//            // New drives
//            foreach (var added in currentDrives.Except(_lastDrives))
//            {
//                try
//                {
//                    var d = new DriveInfo(added);
//                    _logger.LogInformation("💽 New drive detected: {Label} ({Letter}), Type: {Type}, Size: {Size} GB, Format: {Format}",
//                        string.IsNullOrWhiteSpace(d.VolumeLabel) ? "Unnamed" : d.VolumeLabel,
//                        d.Name,
//                        d.DriveType,
//                        Math.Round(d.TotalSize / (1024.0 * 1024 * 1024), 1),
//                        d.DriveFormat);
//                }
//                catch { /* ignore partial drive errors */ }
//            }

//            // Removed drives
//            foreach (var removed in _lastDrives.Except(currentDrives))
//            {
//                _logger.LogInformation("💽 Drive removed: {Letter}", removed);
//            }

//            _lastDrives = currentDrives;
//        }
//        catch (Exception ex)
//        {
//            _logger.LogError("Drive detection failed: {Message}", ex.Message);
//        }
//    }

//    // PROCESS + SERVICE DETECTION
//    // ======================
//    private void DetectProcessAndServiceChanges()
//    {
//        try
//        {
//            // Processes
//            var currentProcs = Process.GetProcesses()
//                .Select(p => p.ProcessName)
//                .ToHashSet(StringComparer.OrdinalIgnoreCase);

//            foreach (var started in currentProcs.Except(_lastProcesses))
//                _logger.LogInformation("⚙️ Process started: {Proc}", started);

//            foreach (var stopped in _lastProcesses.Except(currentProcs))
//                    _logger.LogInformation("⚙️ Process stopped: {Proc}", stopped);

//            _lastProcesses = currentProcs;

//            // Services
//            var currentServices = ServiceController.GetServices()
//                .Where(s => s.Status == ServiceControllerStatus.Running)
//                .Select(s => s.ServiceName)
//                .ToHashSet(StringComparer.OrdinalIgnoreCase);

//            foreach (var started in currentServices.Except(_lastServices))
//                //_logger.LogInformation("🧩 Service started: {Svc}", started);

//            foreach (var stopped in _lastServices.Except(currentServices))
//                //_logger.LogInformation("🧩 Service stopped: {Svc}", stopped);

//            _lastServices = currentServices;
//        }
//        catch (Exception ex)
//        {
//            _logger.LogError("Process/service detection failed: {Message}", ex.Message);
//        }
//    }


//}