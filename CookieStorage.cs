using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Encodings.Web;
using RuSkraping.Models;

namespace RuSkraping;

/// <summary>
/// Manages browser session storage (cookies + User-Agent from WebView2).
/// </summary>
public static class CookieStorage
{
    private static readonly string AppDataFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "RuSkraping");

    private static readonly string SessionFilePath = Path.Combine(AppDataFolder, "session.json");
    private static readonly string LegacyCookiesFilePath = Path.Combine(AppDataFolder, "cookies.json");

    /// <summary>
    /// Saves a full browser session (cookies + User-Agent).
    /// </summary>
    public static void SaveSession(BrowserSession session)
    {
        try
        {
            EnsureDirectoryExists();

            var options = new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };

            var json = JsonSerializer.Serialize(session, options);
            File.WriteAllText(SessionFilePath, json);

            // Keep legacy file in sync for any external tooling
            var cookiesJson = JsonSerializer.Serialize(session.Cookies, options);
            File.WriteAllText(LegacyCookiesFilePath, cookiesJson);
        }
        catch (Exception ex)
        {
            throw new Exception($"Failed to save session: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Loads the browser session, falling back to legacy cookies.json if needed.
    /// </summary>
    public static BrowserSession? LoadSession()
    {
        try
        {
            if (File.Exists(SessionFilePath))
            {
                var json = File.ReadAllText(SessionFilePath);
                var session = JsonSerializer.Deserialize<BrowserSession>(json);
                if (session != null)
                {
                    session = FilterExpiredSession(session);
                    if (session.Cookies.Count == 0)
                        return null;

                    return session;
                }
            }

            var legacyCookies = LoadLegacyCookies();
            if (legacyCookies == null || legacyCookies.Count == 0)
                return null;

            return new BrowserSession
            {
                Cookies = legacyCookies,
                UserAgent = string.Empty,
                ExportedAt = DateTime.UtcNow
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Loads cookies from the current session.
    /// </summary>
    public static List<CookieData>? LoadCookies()
    {
        return LoadSession()?.Cookies;
    }

    /// <summary>
    /// Saves cookies only (legacy compatibility).
    /// </summary>
    public static void SaveCookies(List<CookieData> cookies)
    {
        var session = LoadSession() ?? new BrowserSession();
        session.Cookies = cookies;
        SaveSession(session);
    }

    /// <summary>
    /// Checks if a valid session exists.
    /// </summary>
    public static bool HasValidCookies()
    {
        var session = LoadSession();
        return session != null && session.Cookies.Count > 0;
    }

    /// <summary>
    /// Deletes saved session and cookies.
    /// </summary>
    public static void DeleteCookies()
    {
        try
        {
            if (File.Exists(SessionFilePath))
                File.Delete(SessionFilePath);

            if (File.Exists(LegacyCookiesFilePath))
                File.Delete(LegacyCookiesFilePath);
        }
        catch (Exception ex)
        {
            throw new Exception($"Failed to delete session: {ex.Message}", ex);
        }
    }

    private static List<CookieData>? LoadLegacyCookies()
    {
        if (!File.Exists(LegacyCookiesFilePath))
            return null;

        var json = File.ReadAllText(LegacyCookiesFilePath);
        var cookies = JsonSerializer.Deserialize<List<CookieData>>(json);
        if (cookies == null)
            return null;

        var now = DateTime.UtcNow;
        return cookies.Where(c =>
            c.Session ||
            (c.Expires.HasValue && c.Expires.Value > now)
        ).ToList();
    }

    private static BrowserSession FilterExpiredSession(BrowserSession session)
    {
        var now = DateTime.UtcNow;
        session.Cookies = session.Cookies.Where(c =>
            c.Session ||
            (c.Expires.HasValue && c.Expires.Value > now)
        ).ToList();

        return session;
    }

    private static void EnsureDirectoryExists()
    {
        if (!Directory.Exists(AppDataFolder))
            Directory.CreateDirectory(AppDataFolder);
    }
}
