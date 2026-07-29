namespace RuSkraping.Services;

/// <summary>
/// Thrown when HttpClient receives a Cloudflare challenge instead of the expected page.
/// </summary>
public class CloudflareBlockedException : Exception
{
    public CloudflareBlockedException()
        : base("Cloudflare blocked the request. Please refresh your session by logging in again.")
    {
    }

    public CloudflareBlockedException(string message)
        : base(message)
    {
    }
}
