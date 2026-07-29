namespace RuSkraping.Models;

/// <summary>
/// Browser session exported from WebView2 for use with HttpClient requests.
/// </summary>
public class BrowserSession
{
    public List<CookieData> Cookies { get; set; } = new();
    public string UserAgent { get; set; } = string.Empty;
    public DateTime ExportedAt { get; set; } = DateTime.UtcNow;
}
