using System.IO;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using RuSkraping.Models;

namespace RuSkraping.Services;

/// <summary>
/// Manages WebView2 for RuTracker login and Cloudflare bypass.
/// Exports cookies + User-Agent for fast HttpClient search/downloads.
/// </summary>
public static class RuTrackerBrowserService
{
    public const string BaseUrl = "https://rutracker.org";
    public const string LoginUrl = "https://rutracker.org/forum/login.php";
    public const string ForumIndexUrl = "https://rutracker.org/forum/index.php";
    public const string DefaultLoginRedirect = "index.php";

    private static readonly string UserDataFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "RuSkraping",
        "WebView2");

    private static CoreWebView2Environment? _environment;
    private static readonly SemaphoreSlim EnvironmentLock = new(1, 1);

    public static async Task<CoreWebView2Environment> GetEnvironmentAsync()
    {
        if (_environment != null)
            return _environment;

        await EnvironmentLock.WaitAsync();
        try
        {
            if (_environment != null)
                return _environment;

            Directory.CreateDirectory(UserDataFolder);
            _environment = await CoreWebView2Environment.CreateAsync(null, UserDataFolder);
            return _environment;
        }
        finally
        {
            EnvironmentLock.Release();
        }
    }

    public static async Task InitializeAsync(WebView2 webView)
    {
        var environment = await GetEnvironmentAsync();
        await webView.EnsureCoreWebView2Async(environment);

        webView.CoreWebView2.Settings.AreDefaultScriptDialogsEnabled = true;
        webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
        webView.CoreWebView2.Settings.AreDevToolsEnabled = false;
    }

    public static async Task NavigateToLoginAsync(WebView2 webView, string redirect = DefaultLoginRedirect)
    {
        if (webView.CoreWebView2 == null)
            await InitializeAsync(webView);

        var url = $"{LoginUrl}?redirect={Uri.EscapeDataString(redirect)}";
        webView.CoreWebView2!.Navigate(url);
    }

    public static Task NavigateToForumHomeAsync(WebView2 webView)
    {
        if (webView.CoreWebView2 == null)
            throw new InvalidOperationException("WebView2 is not initialized.");

        webView.CoreWebView2.Navigate(ForumIndexUrl);
        return Task.CompletedTask;
    }

    /// <summary>
    /// If logged in but landed on a 404/error page, navigate to forum home so session is valid.
    /// </summary>
    public static async Task<bool> EnsureValidLandingPageAsync(WebView2 webView)
    {
        if (webView.CoreWebView2 == null)
            return false;

        var loggedIn = await IsLoggedInAsync(webView);
        if (!loggedIn)
            return false;

        if (!await IsErrorPageAsync(webView))
            return true;

        await NavigateToForumHomeAsync(webView);
        await WaitForNavigationAsync(webView, TimeSpan.FromSeconds(20));
        return !await IsErrorPageAsync(webView);
    }

    public static async Task<bool> IsErrorPageAsync(WebView2 webView)
    {
        if (webView.CoreWebView2 == null)
            return false;

        var result = await webView.CoreWebView2.ExecuteScriptAsync("""
            (function() {
                var title = (document.title || '').toLowerCase();
                var body = (document.body && document.body.innerText) ? document.body.innerText.trim().toLowerCase() : '';
                if (title.includes('404') || title.includes('not found') || title.includes('не найден')) return true;
                if (body.startsWith('404') || body.includes('page not found') || body.includes('страница не найдена')) return true;
                return false;
            })();
            """);

        return result.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    public static Task WaitForNavigationAsync(WebView2 webView, TimeSpan timeout)
    {
        if (webView.CoreWebView2 == null)
            return Task.CompletedTask;

        var tcs = new TaskCompletionSource<bool>();
        var core = webView.CoreWebView2;

        void OnCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            core.NavigationCompleted -= OnCompleted;
            tcs.TrySetResult(e.IsSuccess);
        }

        core.NavigationCompleted += OnCompleted;

        using var cts = new CancellationTokenSource(timeout);
        cts.Token.Register(() => tcs.TrySetResult(false));
        return tcs.Task;
    }

    public static async Task<BrowserSession> ExportSessionAsync(WebView2 webView)
    {
        if (webView.CoreWebView2 == null)
            throw new InvalidOperationException("WebView2 is not initialized.");

        var core = webView.CoreWebView2;
        var cookieManager = core.CookieManager;
        var cookies = new List<CookieData>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Collect all profile cookies, then keep rutracker ones.
        foreach (var cookie in await cookieManager.GetCookiesAsync(null))
        {
            if (!IsRuTrackerCookie(cookie))
                continue;

            var key = $"{cookie.Name}|{cookie.Domain}|{cookie.Path}";
            if (!seen.Add(key))
                continue;

            cookies.Add(new CookieData
            {
                Name = cookie.Name,
                Value = cookie.Value,
                Domain = cookie.Domain,
                Path = cookie.Path,
                Secure = cookie.IsSecure == true,
                HttpOnly = cookie.IsHttpOnly == true,
                Expires = cookie.Expires != default ? cookie.Expires : null,
                Session = cookie.Expires == default
            });
        }

        var userAgent = await core.ExecuteScriptAsync("navigator.userAgent");
        userAgent = userAgent.Trim('"').Replace("\\\"", "\"");

        return new BrowserSession
        {
            Cookies = cookies,
            UserAgent = userAgent,
            ExportedAt = DateTime.UtcNow
        };
    }

    public static async Task<bool> HasCloudflareClearanceAsync(WebView2 webView)
    {
        if (webView.CoreWebView2 == null)
            return false;

        var cookies = await webView.CoreWebView2.CookieManager.GetCookiesAsync(null);
        return cookies.Any(c => IsRuTrackerCookie(c) && c.Name == "cf_clearance");
    }

    public static async Task<bool> IsLoggedInAsync(WebView2 webView)
    {
        if (webView.CoreWebView2 == null)
            return false;

        var cookies = await webView.CoreWebView2.CookieManager.GetCookiesAsync(null);
        return cookies.Any(c =>
            IsRuTrackerCookie(c) &&
            (c.Name == "bb_session" || c.Name == "bb_data" || c.Name == "bb_ssl"));
    }

    public static async Task AutoFillCredentialsAsync(WebView2 webView, string username, string password)
    {
        if (webView.CoreWebView2 == null)
            throw new InvalidOperationException("WebView2 is not initialized.");

        var escapedUsername = EscapeForJsString(username);
        var escapedPassword = EscapeForJsString(password);

        var script = $@"
(function() {{
    var userField = document.querySelector('input[name=""login_username""]');
    var passField = document.querySelector('input[name=""login_password""]');
    if (userField) {{ userField.value = '{escapedUsername}'; userField.dispatchEvent(new Event('input', {{ bubbles: true }})); }}
    if (passField) {{ passField.value = '{escapedPassword}'; passField.dispatchEvent(new Event('input', {{ bubbles: true }})); }}
    return !!(userField && passField);
}})();";

        await webView.CoreWebView2.ExecuteScriptAsync(script);
    }

    public static async Task SubmitLoginFormAsync(WebView2 webView)
    {
        if (webView.CoreWebView2 == null)
            throw new InvalidOperationException("WebView2 is not initialized.");

        const string script = @"
(function() {
    var form = document.querySelector('form[action*=""login.php""]') || document.querySelector('form');
    if (form) { form.submit(); return true; }
    var btn = document.querySelector('input[name=""login""]') || document.querySelector('button[type=""submit""]');
    if (btn) { btn.click(); return true; }
    return false;
})();";

        await webView.CoreWebView2.ExecuteScriptAsync(script);
    }

    public static bool IsCloudflareChallengeHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return true;

        return html.Contains("Just a moment", StringComparison.OrdinalIgnoreCase)
            || html.Contains("cf-browser-verification", StringComparison.OrdinalIgnoreCase)
            || html.Contains("challenge-platform", StringComparison.OrdinalIgnoreCase)
            || html.Contains("Checking your browser", StringComparison.OrdinalIgnoreCase)
            || html.Contains("Attention Required", StringComparison.OrdinalIgnoreCase)
            || html.Contains("Enable JavaScript and cookies to continue", StringComparison.OrdinalIgnoreCase);
    }

    private static CoreWebView2BrowsingDataKinds CacheDataKinds =>
        CoreWebView2BrowsingDataKinds.Cookies
        | CoreWebView2BrowsingDataKinds.DiskCache
        | CoreWebView2BrowsingDataKinds.BrowsingHistory
        | CoreWebView2BrowsingDataKinds.IndexedDb
        | CoreWebView2BrowsingDataKinds.LocalStorage
        | CoreWebView2BrowsingDataKinds.CacheStorage;

    /// <summary>
    /// Clears in-browser cache/cookies and optionally the saved HTTP session.
    /// Use when Cloudflare does not appear or the page seems stuck.
    /// </summary>
    public static async Task ClearBrowserCacheAsync(WebView2 webView, bool clearSavedSession = true)
    {
        if (webView.CoreWebView2 != null)
            await webView.CoreWebView2.Profile.ClearBrowsingDataAsync(CacheDataKinds);

        if (clearSavedSession)
            CookieStorage.DeleteCookies();
    }

    /// <summary>
    /// Fully resets the WebView2 profile on disk. Use when a normal cache clear is not enough.
    /// Only call while no WebView2 control is active.
    /// </summary>
    public static async Task ResetBrowserProfileAsync(bool clearSavedSession = true)
    {
        await EnvironmentLock.WaitAsync();
        try
        {
            _environment = null;

            if (Directory.Exists(UserDataFolder))
            {
                try
                {
                    Directory.Delete(UserDataFolder, recursive: true);
                }
                catch (IOException)
                {
                    // Profile may be locked if a browser window is still open.
                    throw new InvalidOperationException(
                        "Could not delete the browser profile. Close the login window and try again.");
                }
            }
        }
        finally
        {
            EnvironmentLock.Release();
        }

        if (clearSavedSession)
            CookieStorage.DeleteCookies();
    }

    private static bool IsRuTrackerCookie(CoreWebView2Cookie cookie)
    {
        return cookie.Domain.Contains("rutracker.org", StringComparison.OrdinalIgnoreCase);
    }

    private static string EscapeForJsString(string value)
    {
        return value
            .Replace("\\", "\\\\")
            .Replace("'", "\\'")
            .Replace("\r", "")
            .Replace("\n", "\\n");
    }
}
