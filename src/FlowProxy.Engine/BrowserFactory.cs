using FlowProxy.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;

namespace FlowProxy.Engine;

/// <summary>
/// Manages Playwright initialization and Chromium browser lifecycle with deterministic executable resolution.
/// </summary>
public sealed class BrowserFactory : IAsyncDisposable
{
    private readonly ILogger<BrowserFactory> _logger;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private IPlaywright? _playwright;
    private IBrowser? _headlessBrowser;
    private IBrowser? _headfulBrowser;
    private int _disposed;

    /// <summary>Initializes a new <see cref="BrowserFactory"/>.</summary>
    public BrowserFactory(ILogger<BrowserFactory> logger)
    {
        _logger = logger;
        EnsureOfflineBrowserPath();
    }

    /// <summary>Resolves PLAYWRIGHT_BROWSERS_PATH to the bundled browsers directory if present.</summary>
    public static void EnsureOfflineBrowserPath()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "browsers"),
            Path.Combine(baseDir, "resources", "browsers")
        ];

        foreach (string dir in candidates)
        {
            if (Directory.Exists(dir))
            {
                Environment.SetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH", dir);
                return;
            }
        }
    }

    /// <summary>
    /// Locates the bundled Chromium executable first, then ms-playwright cache, then system Chrome/Edge as a zero-fail fallback.
    /// </summary>
    public static string? ResolveBrowserExecutablePath()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] searchRoots =
        [
            Path.Combine(baseDir, "browsers"),
            Path.Combine(baseDir, "resources", "browsers"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ms-playwright")
        ];

        foreach (string root in searchRoots)
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            try
            {
                string? chrome = Directory.EnumerateFiles(root, "chrome.exe", SearchOption.AllDirectories)
                    .FirstOrDefault();
                if (!string.IsNullOrEmpty(chrome) && File.Exists(chrome))
                {
                    return chrome;
                }
            }
            catch
            {
                // Continue searching other locations
            }
        }

        // System-installed Chromium fallback (Chrome or Edge on Windows 10/11)
        string[] systemCandidates =
        [
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\Application\chrome.exe"),
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe"
        ];

        return systemCandidates.FirstOrDefault(File.Exists);
    }

    /// <summary>Gets or launches a shared Chromium browser instance for isolated contexts.</summary>
    public async Task<IBrowser> GetBrowserAsync(EngineKind engine, bool headless, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        await _initLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _playwright ??= await Microsoft.Playwright.Playwright.CreateAsync().ConfigureAwait(false);

            IBrowser? current = headless ? _headlessBrowser : _headfulBrowser;
            if (current is { IsConnected: true })
            {
                return current;
            }

            var args = new List<string>
            {
                "--disable-blink-features=AutomationControlled",
                "--no-first-run",
                "--no-default-browser-check",
                "--disable-infobars"
            };

            if (engine == EngineKind.B)
            {
                args.Add("--disable-background-timer-throttling");
                args.Add("--disable-renderer-backgrounding");
            }

            string? executablePath = ResolveBrowserExecutablePath();
            var options = new BrowserTypeLaunchOptions
            {
                Headless = headless,
                Args = args,
                ExecutablePath = executablePath
            };

            IBrowser launched = await _playwright.Chromium.LaunchAsync(options).ConfigureAwait(false);

            if (headless)
            {
                _headlessBrowser = launched;
            }
            else
            {
                _headfulBrowser = launched;
            }

            _logger.LogInformation("Launched Chromium browser (headless={Headless}, engine={Engine}, exe={Exe})",
                headless, engine, executablePath ?? "playwright-default");
            return launched;
        }
        finally
        {
            _initLock.Release();
        }
    }

    /// <summary>Recycles active browser instances to prevent memory growth.</summary>
    public async Task RecycleAsync(CancellationToken ct = default)
    {
        if (_disposed != 0)
        {
            return;
        }

        await _initLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await CloseBrowsersCoreAsync().ConfigureAwait(false);
            _logger.LogInformation("Recycled Chromium browser instances.");
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task CloseBrowsersCoreAsync()
    {
        if (_headlessBrowser is not null)
        {
            await _headlessBrowser.CloseAsync().ConfigureAwait(false);
            _headlessBrowser = null;
        }
        if (_headfulBrowser is not null)
        {
            await _headfulBrowser.CloseAsync().ConfigureAwait(false);
            _headfulBrowser = null;
        }
    }

    /// <summary>Disposes browser instances and Playwright idempotently.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _initLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await CloseBrowsersCoreAsync().ConfigureAwait(false);
            _playwright?.Dispose();
        }
        finally
        {
            _initLock.Release();
            _initLock.Dispose();
        }
    }
}
