using Microsoft.Web.WebView2.Core;
using System.Windows;
using System.Windows.Input;
using RuSkraping.Models;
using RuSkraping.Services;

namespace RuSkraping;

public partial class LoginWindow : Window
{
    private readonly RuTrackerLoginService _loginService = new();
    private bool _browserReady;
    private bool _autoFixing404;

    public bool LoginSuccessful { get; private set; }
    public BrowserSession? Session { get; private set; }
    public List<CookieData>? Cookies => Session?.Cookies;

    public LoginWindow()
    {
        InitializeComponent();

        var credentials = CredentialManager.LoadCredentials();
        if (credentials.HasValue)
            UsernameTextBox.Text = credentials.Value.Username;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "Starting browser...";

        try
        {
            await _loginService.InitializeBrowserAsync(BrowserView);
            BrowserView.CoreWebView2!.NavigationCompleted += BrowserView_NavigationCompleted;
            await _loginService.NavigateToLoginAsync(BrowserView);
            _browserReady = true;
            StatusText.Text = "Waiting for Cloudflare check and login...";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Failed to start browser.";
            MessageBox.Show(
                $"Could not initialize WebView2 browser.\n\n{ex.Message}\n\n" +
                "Make sure the Microsoft Edge WebView2 Runtime is installed.",
                "Browser Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private async void BrowserView_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!_browserReady || _autoFixing404 || BrowserView.CoreWebView2 == null)
            return;

        try
        {
            if (e.HttpStatusCode == 404 || await _loginService.IsErrorPageAsync(BrowserView))
            {
                if (await _loginService.IsLoggedInAsync(BrowserView))
                {
                    _autoFixing404 = true;
                    StatusText.Text = "Fixing redirect — loading forum home...";
                    await RuTrackerBrowserService.NavigateToForumHomeAsync(BrowserView);
                    return;
                }

                StatusText.Text = "Page not found. Try Clear Cache and log in again.";
                return;
            }

            if (await _loginService.IsLoggedInAsync(BrowserView))
                StatusText.Text = "Logged in! Click Save & Continue when ready.";
            else if (await _loginService.HasCloudflareClearanceAsync(BrowserView))
                StatusText.Text = "Cloudflare passed. Log in to RuTracker, then click Save & Continue.";
        }
        catch
        {
            // Non-fatal — user can still continue manually.
        }
        finally
        {
            _autoFixing404 = false;
        }
    }

    private async void AutoFillButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_browserReady)
        {
            MessageBox.Show("Browser is still loading. Please wait.", "Not Ready",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var username = UsernameTextBox.Text.Trim();
        var password = PasswordBox.Password;

        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
        {
            MessageBox.Show("Enter username and password to auto-fill.", "Validation",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            AutoFillButton.IsEnabled = false;
            StatusText.Text = "Filling login form...";

            await RuTrackerBrowserService.AutoFillCredentialsAsync(BrowserView, username, password);
            StatusText.Text = "Credentials filled. Complete any Cloudflare check, then click Save & Continue.";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Auto-fill failed: {ex.Message}", "Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            AutoFillButton.IsEnabled = true;
        }
    }

    private async void ClearCacheButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_browserReady)
        {
            MessageBox.Show("Browser is still loading. Please wait.", "Not Ready",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var confirm = MessageBox.Show(
            "Clear browser cache and saved session?\n\n" +
            "This reloads RuTracker fresh so Cloudflare can run again.",
            "Clear Cache",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
            return;

        ClearCacheButton.IsEnabled = false;
        ContinueButton.IsEnabled = false;
        AutoFillButton.IsEnabled = false;
        StatusText.Text = "Clearing cache...";

        try
        {
            await _loginService.ClearBrowserCacheAsync(BrowserView);
            await _loginService.NavigateToLoginAsync(BrowserView);
            StatusText.Text = "Cache cleared. Complete the Cloudflare check, then log in.";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to clear cache: {ex.Message}", "Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
            StatusText.Text = "Failed to clear cache.";
        }
        finally
        {
            ClearCacheButton.IsEnabled = true;
            ContinueButton.IsEnabled = true;
            AutoFillButton.IsEnabled = true;
        }
    }

    private async void ContinueButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_browserReady)
        {
            MessageBox.Show("Browser is still loading. Please wait.", "Not Ready",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        ContinueButton.IsEnabled = false;
        CancelButton.IsEnabled = false;
        AutoFillButton.IsEnabled = false;
        StatusText.Text = "Saving session...";

        try
        {
            StatusText.Text = "Verifying session...";
            await _loginService.EnsureValidLandingPageAsync(BrowserView);

            var session = await _loginService.ExportSessionAsync(BrowserView);
            var loggedIn = await _loginService.IsLoggedInAsync(BrowserView);
            var hasCf = await _loginService.HasCloudflareClearanceAsync(BrowserView);

            if (session.Cookies.Count == 0)
            {
                MessageBox.Show("No cookies found. Please log in to RuTracker first.",
                    "Not Logged In", MessageBoxButton.OK, MessageBoxImage.Warning);
                StatusText.Text = "No session cookies found.";
                return;
            }

            if (!loggedIn)
            {
                var proceed = MessageBox.Show(
                    "RuTracker login was not detected.\n\n" +
                    "You can continue anyway if you finished the Cloudflare check, " +
                    "but search may fail without a valid bb_session cookie.\n\nContinue anyway?",
                    "Login Not Detected",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);

                if (proceed != MessageBoxResult.Yes)
                {
                    StatusText.Text = "Please log in, then click Save & Continue.";
                    return;
                }
            }

            if (!hasCf)
            {
                var proceed = MessageBox.Show(
                    "Cloudflare clearance cookie (cf_clearance) was not found.\n\n" +
                    "HTTP search may be blocked. Complete the Cloudflare check in the browser first.\n\nContinue anyway?",
                    "Cloudflare Warning",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);

                if (proceed != MessageBoxResult.Yes)
                {
                    StatusText.Text = "Complete the Cloudflare check, then try again.";
                    return;
                }
            }

            CookieStorage.SaveSession(session);
            Session = session;
            LoginSuccessful = true;

            var username = UsernameTextBox.Text.Trim();
            var password = PasswordBox.Password;
            if (!string.IsNullOrEmpty(username) && !string.IsNullOrEmpty(password))
                CredentialManager.SaveCredentials(username, password);

            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to save session: {ex.Message}", "Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
            StatusText.Text = "Failed to save session.";
        }
        finally
        {
            ContinueButton.IsEnabled = true;
            CancelButton.IsEnabled = true;
            AutoFillButton.IsEnabled = true;
        }
    }

    private void Grid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (BrowserView.CoreWebView2 != null)
            BrowserView.CoreWebView2.NavigationCompleted -= BrowserView_NavigationCompleted;

        DialogResult = false;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (BrowserView.CoreWebView2 != null)
            BrowserView.CoreWebView2.NavigationCompleted -= BrowserView_NavigationCompleted;

        base.OnClosed(e);
    }
}
