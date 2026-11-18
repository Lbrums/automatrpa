using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AutomatRpa.Core.Host.Api;

/// <summary>Serves the static web UI on the API's origin (ADR-008, DEC-74; AP-06; CA-016.4): the files of the
/// built <c>web/dist</c> folder, and <c>index.html</c> for every other GET outside <c>/api/</c>, rendered per
/// response with a fresh nonce in <c>&lt;meta name="csp-nonce"&gt;</c> and the reference policy of ADR-008 with
/// the same nonce. Only known file kinds are served and only from inside the folder; hashed assets are cached,
/// <c>index.html</c> never.</summary>
public static class WebUi
{
    /// <summary>The placeholder of the built <c>index.html</c>.</summary>
    public const string NoncePlaceholder = "__CSP_NONCE__";

    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".js"] = "text/javascript; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".svg"] = "image/svg+xml",
        [".png"] = "image/png",
        [".ico"] = "image/x-icon",
        [".woff2"] = "font/woff2",
        [".json"] = "application/json",
        [".txt"] = "text/plain; charset=utf-8",
    };

    /// <summary>The policy of a response whose styles carry <paramref name="nonce"/> (ADR-008).</summary>
    public static string Policy(string nonce) =>
        "default-src 'self'; script-src 'self'; style-src 'self' 'nonce-" + nonce + "'; img-src 'self' blob:; font-src 'self'; "
        + "connect-src 'self'; worker-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";

    /// <summary>Maps the UI of <paramref name="root"/> on <paramref name="app"/>; without a folder, every page is 404.</summary>
    public static void Map(WebApplication app, string? root)
    {
        ArgumentNullException.ThrowIfNull(app);
        var folder = root is not null && System.IO.File.Exists(Path.Combine(root, "index.html")) ? Path.GetFullPath(root) : null;
        app.MapMethods("/{**path}", [HttpMethods.Get, HttpMethods.Head], (HttpContext http, string? path) => Serve(http, folder, path));
    }

    private static async Task Serve(HttpContext http, string? folder, string? path)
    {
        if (folder is null)
        {
            http.Response.StatusCode = 404;
            return;
        }

        // The API's own 404 answers under /api; this route never shadows it.
        if (http.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            await PublicApi.Problem(http, 404, "resource.not_found", "Not found", null).ConfigureAwait(false);
            return;
        }

        if (FileOf(folder, path) is { } file)
        {
            http.Response.ContentType = Types[Path.GetExtension(file)];
            if (path!.StartsWith("assets/", StringComparison.Ordinal))
            {
                http.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            }

            await http.Response.SendFileAsync(file, http.RequestAborted).ConfigureAwait(false);
            return;
        }

        if (path is not null && Path.HasExtension(path))
        {
            // A missing file, not a page of the application.
            http.Response.StatusCode = 404;
            return;
        }

        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
        var html = (await System.IO.File.ReadAllTextAsync(Path.Combine(folder, "index.html"), http.RequestAborted).ConfigureAwait(false))
            .Replace(NoncePlaceholder, nonce, StringComparison.Ordinal);
        http.Response.Headers.ContentSecurityPolicy = Policy(nonce);
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        http.Response.Headers.CacheControl = "no-store";
        http.Response.ContentType = "text/html; charset=utf-8";
        await http.Response.WriteAsync(html, Encoding.UTF8, http.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>The full path of <paramref name="path"/> when it is a file of a known kind inside
    /// <paramref name="folder"/>; null otherwise (a path that leaves the folder included).</summary>
    private static string? FileOf(string folder, string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Contains('\\', StringComparison.Ordinal) || path.Contains(':', StringComparison.Ordinal)
            || !Types.ContainsKey(Path.GetExtension(path)))
        {
            return null;
        }

        var full = Path.GetFullPath(Path.Combine(folder, path));
        var inside = full.StartsWith(folder + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        return inside && System.IO.File.Exists(full) ? full : null;
    }
}
