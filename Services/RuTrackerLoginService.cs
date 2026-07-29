using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using RuSkraping.Models;

namespace RuSkraping.Services;

/// <summary>
/// Handles RuTracker login via embedded WebView2 browser.
/// </summary>
public class RuTrackerLoginService
{
    public Task InitializeBrowserAsync(WebView2 webView) =>
        RuTrackerBrowserService.InitializeAsync(webView);

    public Task NavigateToLoginAsync(WebView2 webView, string redirect = "tracker.php?nm=") =>
        RuTrackerBrowserService.NavigateToLoginAsync(webView, redirect);

    public Task<BrowserSession> ExportSessionAsync(WebView2 webView) =>
        RuTrackerBrowserService.ExportSessionAsync(webView);

    public Task<bool> IsLoggedInAsync(WebView2 webView) =>
        RuTrackerBrowserService.IsLoggedInAsync(webView);

    public Task<bool> HasCloudflareClearanceAsync(WebView2 webView) =>
        RuTrackerBrowserService.HasCloudflareClearanceAsync(webView);

    public Task ClearBrowserCacheAsync(WebView2 webView, bool clearSavedSession = true) =>
        RuTrackerBrowserService.ClearBrowserCacheAsync(webView, clearSavedSession);

    public Task ResetBrowserProfileAsync(bool clearSavedSession = true) =>
        RuTrackerBrowserService.ResetBrowserProfileAsync(clearSavedSession);

    public Task<bool> EnsureValidLandingPageAsync(WebView2 webView) =>
        RuTrackerBrowserService.EnsureValidLandingPageAsync(webView);

    public Task<bool> IsErrorPageAsync(WebView2 webView) =>
        RuTrackerBrowserService.IsErrorPageAsync(webView);

    public async Task<LoginResult> TryAutoLoginAsync(WebView2 webView, string username, string password)
    {
        await RuTrackerBrowserService.AutoFillCredentialsAsync(webView, username, password);
        await Task.Delay(500);
        await RuTrackerBrowserService.SubmitLoginFormAsync(webView);

        await WaitForNavigationAsync(webView, TimeSpan.FromSeconds(30));

        var session = await ExportSessionAsync(webView);
        var loggedIn = await IsLoggedInAsync(webView);

        return new LoginResult
        {
            Success = loggedIn && session.Cookies.Count > 0,
            Session = session,
            Cookies = session.Cookies
        };
    }

    private static async Task WaitForNavigationAsync(WebView2 webView, TimeSpan timeout)
    {
        if (webView.CoreWebView2 == null)
            return;

        var tcs = new TaskCompletionSource<bool>();
        void OnNavCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            webView.CoreWebView2!.NavigationCompleted -= OnNavCompleted;
            tcs.TrySetResult(true);
        }

        webView.CoreWebView2.NavigationCompleted += OnNavCompleted;

        using var cts = new CancellationTokenSource(timeout);
        await using var _ = cts.Token.Register(() => tcs.TrySetResult(false));
        await tcs.Task;
        await Task.Delay(1500);
    }
}

public class LoginResult
{
    public bool Success { get; set; }
    public List<CookieData> Cookies { get; set; } = new();
    public BrowserSession? Session { get; set; }
}
