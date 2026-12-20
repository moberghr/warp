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
// as. The login counts attempts from such browsers for that username together, apart from everyone else's
// (WarpDashboardLoginThrottle). A cookie that does not unprotect (tampered, malformed, from another key ring), has
// expired or names another username is read exactly like no cookie.
internal sealed class WarpDashboardKnownBrowser
{
    internal const string CookieName = ".Warp.Login";

    internal static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);

    internal const string Purpose = "Warp.Dashboard.Login.v1";

    private readonly IDataProtector _protector;
    private readonly TimeProvider _time;
    private readonly IOptionsMonitor<CookieAuthenticationOptions> _cookieOptions;

    public WarpDashboardKnownBrowser(IDataProtectionProvider dataProtection, TimeProvider time, IOptionsMonitor<CookieAuthenticationOptions> cookieOptions)
    {
        _protector = dataProtection.CreateProtector(Purpose);
        _time = time;
        _cookieOptions = cookieOptions;
    }

    // Whether the request carries a cookie issued for username.
    public bool HasSignedIn(HttpRequest request, string username)
    {
        if (!request.Cookies.TryGetValue(CookieName, out var value) || string.IsNullOrEmpty(value))
        {
            return false;
        }

        string payload;
        try
        {
            payload = Encoding.UTF8.GetString(_protector.Unprotect(WebEncoders.Base64UrlDecode(value)));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return false;
        }

        // "{expiry, Unix seconds}\n{username}": the username goes last, so a line break in it cannot move the expiry.
        var parts = payload.Split('\n', 2);
        if (parts.Length != 2 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var expires))
        {
            return false;
        }

        // Ordinal, not ignoring case: a validator may treat names that differ only in case as different accounts.
        return _time.GetUtcNow().ToUnixTimeSeconds() < expires && string.Equals(parts[1], username, StringComparison.Ordinal);
    }

    // Every sign-in renews the cookie, so a browser in use keeps it.
    public void Issue(HttpResponse response, string username)
    {
        var expires = _time.GetUtcNow() + Lifetime;
        var payload = string.Create(CultureInfo.InvariantCulture, $"{expires.ToUnixTimeSeconds()}\n{username}");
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
