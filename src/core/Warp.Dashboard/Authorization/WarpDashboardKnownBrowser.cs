using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace Warp.Dashboard;

// A browser that has signed in carries a cookie, protected by Data Protection, naming the username it signed in
// as and a random id. The login counts that browser's attempts for that username by the id
// (WarpDashboardLoginThrottle). A cookie that does not unprotect (tampered, malformed, from another key ring), has
// expired or names another username is read exactly like no cookie.
internal sealed class WarpDashboardKnownBrowser
{
    internal const string CookieName = ".Warp.Login";

    internal static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);

    private const string Purpose = "Warp.Dashboard.Login.v1";

    private readonly IDataProtector _protector;
    private readonly TimeProvider _time;
    private readonly IOptionsMonitor<CookieAuthenticationOptions> _cookieOptions;

    public WarpDashboardKnownBrowser(IDataProtectionProvider dataProtection, TimeProvider time, IOptionsMonitor<CookieAuthenticationOptions> cookieOptions)
    {
        _protector = dataProtection.CreateProtector(Purpose);
        _time = time;
        _cookieOptions = cookieOptions;
    }

    // The browser's id when the request carries a cookie issued for username, otherwise null.
    public string? Read(HttpRequest request, string username)
    {
        if (!request.Cookies.TryGetValue(CookieName, out var value) || string.IsNullOrEmpty(value))
        {
            return null;
        }

        string payload;
        try
        {
            payload = Encoding.UTF8.GetString(_protector.Unprotect(WebEncoders.Base64UrlDecode(value)));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }

        // "{expiry, Unix seconds}\n{id}\n{username}": the username goes last, so a line break in it cannot move the
        // other two.
        var parts = payload.Split('\n', 3);
        if (parts.Length != 3 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var expires))
        {
            return null;
        }

        if (_time.GetUtcNow().ToUnixTimeSeconds() >= expires)
        {
            return null;
        }

        return string.Equals(parts[2], username, StringComparison.OrdinalIgnoreCase) ? parts[1] : null;
    }

    // A new id on every sign-in: the old one's count was reset by the same sign-in, so nothing carries over.
    public void Issue(HttpResponse response, string username)
    {
        var expires = _time.GetUtcNow() + Lifetime;
        var id = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(16));
        var payload = string.Create(CultureInfo.InvariantCulture, $"{expires.ToUnixTimeSeconds()}\n{id}\n{username}");
        var value = WebEncoders.Base64UrlEncode(_protector.Protect(Encoding.UTF8.GetBytes(payload)));

        response.Cookies.Append(
            CookieName,
            value,
            new CookieOptions
            {
                HttpOnly = true,

                // Always, like the login cookie: browsers treat http://localhost as a secure context.
                Secure = true,
                SameSite = SameSiteMode.Strict,
                Path = _cookieOptions.Get(WarpDashboardDefaults.AuthenticationScheme).Cookie.Path,
                Expires = expires,
                IsEssential = true,
            });
    }
}
