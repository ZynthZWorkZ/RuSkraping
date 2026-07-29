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

    public static async Task NavigateToLoginAsync(WebView2 webView, string redirect = "tracker.php?nm=")
    {
        if (webView.CoreWebView2 == null)
            await InitializeAsync(webView);

        var url = $"{LoginUrl}?redirect={Uri.EscapeDataString(redirect)}";
        webView.CoreWebView2!.Navigate(url);
    }

    public static async Task<BrowserSession> ExportSessionAsync(WebView2 webView)
    {
        if (webView.CoreWebView2 == null)
            throw new InvalidOperationException("WebView2 is not initialized.");

        var core = webView.CoreWebView2;
        var cookieManager = core.CookieManager;
        var cookies = new List<CookieData>();

        foreach (var cookie in await cookieManager.GetCookiesAsync(BaseUrl))
        {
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

        var cookies = await webView.CoreWebView2.CookieManager.GetCookiesAsync(BaseUrl);
        return cookies.Any(c => c.Name == "cf_clearance");
    }

    public static async Task<bool> IsLoggedInAsync(WebView2 webView)
    {
        if (webView.CoreWebView2 == null)
            return false;

        var url = webView.CoreWebView2.Source ?? string.Empty;
        if (url.Contains("login.php", StringComparison.OrdinalIgnoreCase))
            return false;

        var cookies = await webView.CoreWebView2.CookieManager.GetCookiesAsync(BaseUrl);
        return cookies.Any(c => c.Name == "bb_session" || c.Name == "bb_data");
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

    private static string EscapeForJsString(string value)
    {
        return value
            .Replace("\\", "\\\\")
            .Replace("'", "\\'")
            .Replace("\r", "")
            .Replace("\n", "\\n");
    }
}
