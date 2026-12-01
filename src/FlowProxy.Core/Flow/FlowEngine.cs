using FlowProxy.Core.Behaviour;
using FlowProxy.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;

namespace FlowProxy.Core.Flow;

/// <summary>
/// Outcome of executing a multi-stage flow in one browser context.
/// </summary>
public sealed class FlowExecutionResult
{
    /// <summary>Whether the final enabled stage completed successfully.</summary>
    public bool Succeeded { get; set; }

    /// <summary>1-based index of the highest stage reached.</summary>
    public int StageReached { get; set; }

    /// <summary>Classified error if failed.</summary>
    public ErrorClass ErrorClass { get; set; } = ErrorClass.None;

    /// <summary>Error detail message.</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>Extracted values keyed by step value/selector.</summary>
    public Dictionary<string, string> Extracted { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Captured screenshot paths.</summary>
    public List<string> Screenshots { get; } = [];
}

/// <summary>
/// Executes multi-stage flows sequentially inside one isolated browser context with patient challenge polling and overlay-safe clicks.
/// </summary>
public sealed class FlowEngine
{
    private static readonly string[] HardBlockKeywords =
    [
        "access denied",
        "you have been blocked",
        "attention required! | cloudflare",
        "too many requests",
        "error 1020"
    ];

    private readonly ILogger<FlowEngine> _logger;

    /// <summary>Initializes a new <see cref="FlowEngine"/>.</summary>
    public FlowEngine(ILogger<FlowEngine> logger)
    {
        _logger = logger;
    }

    /// <summary>Executes all enabled stages of <paramref name="template"/> sequentially.</summary>
    public async Task<FlowExecutionResult> ExecuteAsync(
        IBrowserContext context,
        FlowTemplate template,
        Profile profile,
        double behaviourIntensity,
        Func<IPage, int, CancellationToken, Task<string?>>? captureScreenshotAsync,
        CancellationToken ct = default)
    {
        var result = new FlowExecutionResult();
        var humanizer = new Humanizer(profile.Seed, behaviourIntensity);
        var rng = new Random(profile.Seed ^ 0x5A17);

        List<FlowStage> enabledStages = template.Stages.Where(s => s.Enabled).ToList();
        if (enabledStages.Count == 0)
        {
            result.ErrorClass = ErrorClass.StageAbort;
            result.ErrorMessage = "No enabled stages in flow.";
            return result;
        }

        IPage page = context.Pages.Count > 0 ? context.Pages[0] : await context.NewPageAsync().ConfigureAwait(false);

        for (int i = 0; i < enabledStages.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            FlowStage stage = enabledStages[i];
            int stageNum = i + 1;
            result.StageReached = stageNum;

            try
            {
                int? initialStatus = null;
                if (!string.IsNullOrWhiteSpace(stage.Url))
                {
                    string targetUrl = stage.Url;
                    if (stage.RelativeToPrevious && Uri.TryCreate(page.Url, UriKind.Absolute, out Uri? baseUri) &&
                        Uri.TryCreate(baseUri, stage.Url, out Uri? resolved))
                    {
                        targetUrl = resolved.ToString();
                    }

                    _logger.LogInformation("[Stage {Stage}] Navigating to {Url}", stageNum, targetUrl);
                    IResponse? navResponse = await page.GotoAsync(targetUrl, new PageGotoOptions
                    {
                        WaitUntil = WaitUntilState.DOMContentLoaded,
                        Timeout = stage.TimeoutMs
                    }).ConfigureAwait(false);

                    initialStatus = navResponse?.Status;
                    string title = await SafeGetTitleAsync(page).ConfigureAwait(false);
                    _logger.LogInformation("[Stage {Stage}] Loaded HTTP {Status} | Title='{Title}' | URL={Url}",
                        stageNum, initialStatus?.ToString() ?? "?", title, page.Url);

                    // Patiently poll if Cloudflare/JS check ("Just a moment...") is active instead of closing after 5s
                    if (initialStatus is 403 or 429 or 503 || title.Contains("just a moment", StringComparison.OrdinalIgnoreCase))
                    {
                        int pollBudgetMs = Math.Max(15_000, stage.TimeoutMs);
                        _logger.LogInformation("[Stage {Stage}] Verification/JS check active; waiting up to {Sec}s for target page to load...",
                            stageNum, pollBudgetMs / 1000);
                        await WaitForChallengeClearAsync(page, pollBudgetMs, stageNum, ct).ConfigureAwait(false);
                    }
                }
                else
                {
                    _logger.LogInformation("[Stage {Stage}] Continuing on current page {Url}", stageNum, page.Url);
                    try
                    {
                        await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new PageWaitForLoadStateOptions
                        {
                            Timeout = Math.Min(stage.TimeoutMs, 20_000)
                        }).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Page may already be loaded
                    }
                }

                // Wait floor (e.g. Stage 2 wait configured by user)
                int floorWait = rng.Next(Math.Max(0, stage.MinWaitMs), Math.Max(stage.MinWaitMs, stage.MaxWaitMs) + 1);
                if (floorWait > 0)
                {
                    _logger.LogInformation("[Stage {Stage}] Waiting {Ms}ms before interaction...", stageNum, floorWait);
                    await Task.Delay(floorWait, ct).ConfigureAwait(false);
                }

                await CheckForHardBlockAsync(page, initialStatus, stageNum).ConfigureAwait(false);

                if (stage.PreScroll.Enabled && stage.PreScroll.MaxMoves > 0)
                {
                    int moves = rng.Next(stage.PreScroll.MinMoves, stage.PreScroll.MaxMoves + 1);
                    await humanizer.ScrollAsync(page, moves, ct).ConfigureAwait(false);
                }

                await humanizer.MicroIdleAsync(ct).ConfigureAwait(false);

                // Execute steps
                foreach (FlowStep step in stage.Steps)
                {
                    ct.ThrowIfCancellationRequested();
                    int pageCountBefore = context.Pages.Count;

                    try
                    {
                        _logger.LogInformation("[Stage {Stage}] Executing step '{Type}' on selectors [{Selectors}]",
                            stageNum, step.Type, string.Join(", ", step.Selectors.Take(3)));
                        await ExecuteStepAsync(page, step, humanizer, stage.TimeoutMs, result.Extracted, _logger, stageNum, ct).ConfigureAwait(false);
                        _logger.LogInformation("[Stage {Stage}] Step '{Type}' completed! Current URL={Url}", stageNum, step.Type, page.Url);
                    }
                    catch when (step.Optional)
                    {
                        _logger.LogDebug("Optional step {Type} skipped on stage {Stage}", step.Type, stageNum);
                    }

                    // Attach to newest page if a click opened a new tab/window
                    if (context.Pages.Count > pageCountBefore)
                    {
                        page = context.Pages[^1];
                        _logger.LogInformation("[Stage {Stage}] Switched to newly opened tab: {Url}", stageNum, page.Url);
                        await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new PageWaitForLoadStateOptions { Timeout = stage.TimeoutMs }).ConfigureAwait(false);
                    }

                    await humanizer.MicroIdleAsync(ct).ConfigureAwait(false);
                }

                if (captureScreenshotAsync is not null)
                {
                    string? shot = await captureScreenshotAsync(page, stageNum, ct).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(shot))
                    {
                        result.Screenshots.Add(shot);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ErrorClass cls = ClassifyException(ex);
                string curTitle = await SafeGetTitleAsync(page).ConfigureAwait(false);
                _logger.LogWarning(ex, "[Stage {Stage}] Failed with {ErrorClass} | URL={Url} | Title='{Title}' | Msg={Msg}",
                    stageNum, cls, page.Url, curTitle, ex.Message);

                if (stage.OnFail.Equals("skipStage", StringComparison.OrdinalIgnoreCase) && i < enabledStages.Count - 1)
                {
                    continue;
                }

                if (stage.OnFail.Equals("continue", StringComparison.OrdinalIgnoreCase))
                {
                    if (i == enabledStages.Count - 1)
                    {
                        result.Succeeded = true;
                        return result;
                    }
                    continue;
                }

                result.Succeeded = false;
                result.ErrorClass = cls;
                result.ErrorMessage = $"[Stage {stageNum} | {page.Url} | Title='{curTitle}'] {ex.Message}";
                return result;
            }
        }

        result.Succeeded = true;
        _logger.LogInformation("Flow '{Name}' completed all {Count} stages successfully! Final URL={Url}",
            template.Name, enabledStages.Count, page.Url);
        return result;
    }

    private async Task WaitForChallengeClearAsync(IPage page, int timeoutMs, int stageNum, CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await page.Locator("#btn-main").CountAsync().ConfigureAwait(false) > 0)
                {
                    _logger.LogInformation("[Stage {Stage}] Target button #btn-main appeared! Verification passed.", stageNum);
                    return;
                }

                string title = await SafeGetTitleAsync(page).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(title) &&
                    !title.Contains("just a moment", StringComparison.OrdinalIgnoreCase) &&
                    !title.Contains("attention required", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogInformation("[Stage {Stage}] Challenge cleared; new Title='{Title}'", stageNum, title);
                    return;
                }
            }
            catch
            {
                // Navigation in progress
            }

            await Task.Delay(500, ct).ConfigureAwait(false);
        }
    }

    private static async Task<string> SafeGetTitleAsync(IPage page)
    {
        try
        {
            return await page.TitleAsync().ConfigureAwait(false);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static async Task ExecuteStepAsync(
        IPage page,
        FlowStep step,
        Humanizer humanizer,
        int stageTimeoutMs,
        Dictionary<string, string> extracted,
        ILogger logger,
        int stageNum,
        CancellationToken ct)
    {
        int timeout = step.TimeoutMs ?? stageTimeoutMs;
        string type = step.Type.ToLowerInvariant();

        switch (type)
        {
            case "click":
            {
                ILocator loc = await SelectorResolver.ResolveVisibleEnabledAsync(page, step.Selectors, timeout, ct).ConfigureAwait(false);
                try
                {
                    await loc.ScrollIntoViewIfNeededAsync(new LocatorScrollIntoViewIfNeededOptions { Timeout = 5000 }).ConfigureAwait(false);
                }
                catch
                {
                    // Element already in viewport
                }

                LocatorBoundingBoxResult? box = await loc.BoundingBoxAsync().ConfigureAwait(false);
                if (box is not null)
                {
                    await humanizer.MoveMouseAsync(page, box.X + box.Width / 2.0, box.Y + box.Height / 2.0, ct).ConfigureAwait(false);
                }

                try
                {
                    // Short 3s attempt for normal click; if an ad overlay (e.g. #dontfoid) intercepts, force-click immediately
                    await loc.ClickAsync(new LocatorClickOptions { Timeout = 3000 }).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex.Message.Contains("intercepts pointer events", StringComparison.OrdinalIgnoreCase) || ex is TimeoutException)
                {
                    logger.LogInformation("[Stage {Stage}] Overlay intercepted pointer events; performing Force click...", stageNum);
                    try
                    {
                        await loc.ClickAsync(new LocatorClickOptions { Force = true, Timeout = 5000 }).ConfigureAwait(false);
                    }
                    catch
                    {
                        logger.LogInformation("[Stage {Stage}] Force click blocked; dispatching DOM click on element...", stageNum);
                        await loc.EvaluateAsync("el => el.click()").ConfigureAwait(false);
                    }
                }
                break;
            }
            case "type":
            {
                ILocator loc = await SelectorResolver.ResolveVisibleEnabledAsync(page, step.Selectors, timeout, ct).ConfigureAwait(false);
                await humanizer.TypeAsync(loc, step.Text ?? string.Empty, ct).ConfigureAwait(false);
                break;
            }
            case "hover":
            {
                ILocator loc = await SelectorResolver.ResolveVisibleEnabledAsync(page, step.Selectors, timeout, ct).ConfigureAwait(false);
                LocatorBoundingBoxResult? box = await loc.BoundingBoxAsync().ConfigureAwait(false);
                if (box is not null)
                {
                    await humanizer.MoveMouseAsync(page, box.X + box.Width / 2.0, box.Y + box.Height / 2.0, ct).ConfigureAwait(false);
                }
                await loc.HoverAsync(new LocatorHoverOptions { Timeout = timeout }).ConfigureAwait(false);
                break;
            }
            case "wait":
            {
                int ms = step.TimeoutMs ?? 1000;
                await Task.Delay(ms, ct).ConfigureAwait(false);
                break;
            }
            case "waitfor":
            {
                await SelectorResolver.ResolveVisibleEnabledAsync(page, step.Selectors, timeout, ct).ConfigureAwait(false);
                break;
            }
            case "waitgone":
            {
                await SelectorResolver.WaitGoneAsync(page, step.Selectors, timeout, ct).ConfigureAwait(false);
                break;
            }
            case "scroll":
            {
                int moves = int.TryParse(step.Value, out int parsed) ? Math.Clamp(parsed, 1, 10) : 2;
                await humanizer.ScrollAsync(page, moves, ct).ConfigureAwait(false);
                break;
            }
            case "extract":
            {
                ILocator loc = await SelectorResolver.ResolveVisibleEnabledAsync(page, step.Selectors, timeout, ct).ConfigureAwait(false);
                string val = string.IsNullOrWhiteSpace(step.Value)
                    ? await loc.InnerTextAsync(new LocatorInnerTextOptions { Timeout = timeout }).ConfigureAwait(false)
                    : (await loc.GetAttributeAsync(step.Value, new LocatorGetAttributeOptions { Timeout = timeout }).ConfigureAwait(false)) ?? string.Empty;
                extracted[step.Text ?? step.Selectors[0]] = val;
                break;
            }
            case "assert":
            {
                ILocator loc = await SelectorResolver.ResolveVisibleEnabledAsync(page, step.Selectors, timeout, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(step.Text))
                {
                    string actual = await loc.InnerTextAsync(new LocatorInnerTextOptions { Timeout = timeout }).ConfigureAwait(false);
                    if (!actual.Contains(step.Text, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new FlowAssertionException($"Expected text '{step.Text}' not found in '{actual}'.");
                    }
                }
                break;
            }
        }
    }

    private static async Task CheckForHardBlockAsync(IPage page, int? initialStatus, int stageNum)
    {
        try
        {
            if (await page.Locator("#btn-main").CountAsync().ConfigureAwait(false) > 0)
            {
                return;
            }

            string title = (await page.TitleAsync().ConfigureAwait(false)).ToLowerInvariant();
            string snippet = (await page.EvaluateAsync<string>("() => (document.body && document.body.innerText) ? document.body.innerText.slice(0, 1200) : ''")
                .ConfigureAwait(false)).ToLowerInvariant();

            foreach (string kw in HardBlockKeywords)
            {
                if (title.Contains(kw, StringComparison.Ordinal) || snippet.Contains(kw, StringComparison.Ordinal))
                {
                    throw new FlowBlockedException(ErrorClass.BlockPage, $"Detected BlockPage via keyword '{kw}' (HTTP {initialStatus?.ToString() ?? "?"}).");
                }
            }

            if (title.Contains("just a moment", StringComparison.Ordinal))
            {
                throw new FlowBlockedException(ErrorClass.Challenge, $"Verification challenge did not complete within configured wait timeout on stage {stageNum}.");
            }
        }
        catch (FlowBlockedException)
        {
            throw;
        }
        catch
        {
            // Ignore evaluation errors during navigation transitions
        }
    }

    /// <summary>Classifies Playwright/network exceptions into <see cref="ErrorClass"/>.</summary>
    public static ErrorClass ClassifyException(Exception ex)
    {
        if (ex is FlowBlockedException fbe)
        {
            return fbe.ErrorClass;
        }

        if (ex is FlowAssertionException)
        {
            return ErrorClass.StageAbort;
        }

        string msg = ex.Message.ToLowerInvariant();
        if (msg.Contains("err_proxy_auth") || msg.Contains("407"))
        {
            return ErrorClass.ProxyAuth;
        }
        if (msg.Contains("err_name_not_resolved") || msg.Contains("dns"))
        {
            return ErrorClass.DnsFail;
        }
        if (msg.Contains("err_connection_reset") || msg.Contains("err_connection_closed") ||
            msg.Contains("err_empty_response") || msg.Contains("err_tunnel_connection_failed") || msg.Contains("socket"))
        {
            return ErrorClass.NetReset;
        }
        if (msg.Contains("err_timed_out") || msg.Contains("err_proxy_"))
        {
            return ErrorClass.NetTimeout;
        }
        if (msg.Contains("intercepts pointer events"))
        {
            return ErrorClass.ClickIntercepted;
        }
        if (msg.Contains("selector cascade timed out") || msg.Contains("waiting for locator"))
        {
            return ErrorClass.SelectorNotFound;
        }
        if (ex is TimeoutException || msg.Contains("timeout"))
        {
            return ErrorClass.NavTimeout;
        }
        if (msg.Contains("target closed") || msg.Contains("browser has been closed") || msg.Contains("crash"))
        {
            return ErrorClass.Crash;
        }
        return ErrorClass.StageAbort;
    }
}

/// <summary>Exception thrown when a block page or bot challenge is detected.</summary>
public sealed class FlowBlockedException(ErrorClass errorClass, string message) : Exception(message)
{
    /// <summary>Classified block error.</summary>
    public ErrorClass ErrorClass { get; } = errorClass;
}

/// <summary>Exception thrown when an assert step fails.</summary>
public sealed class FlowAssertionException(string message) : Exception(message);
