using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AutomatRpa.Core.Host.Api;

/// <summary>What the public API works on, given by the host.</summary>
/// <param name="ProductVersion">The core's version.</param>
/// <param name="Authentication">Local login, browser sessions and person tokens (RF-019, DEC-112).</param>
/// <param name="Roles">The role grants of a person, read on every request.</param>
/// <param name="Installation">Reads the installation and its environments (RF-026).</param>
/// <param name="Maintenance">The core runs in maintenance mode: every route but the liveness answers 503
/// (ADR-013, rule 7).</param>
/// <param name="WebRoot">The folder of the built web UI (<c>web/dist</c>), served on the same origin (ADR-008);
/// null serves none.</param>
public sealed record PublicApiContext(string ProductVersion, LocalAuthentication Authentication, RoleGrants Roles, Func<Installation?> Installation, bool Maintenance,
    string? WebRoot = null)
{
    /// <summary>The service accounts whose tokens authenticate external systems (RF-017, CA-019.4); null where
    /// the host serves none.</summary>
    public ServiceAccounts? ServiceAccounts { get; init; }

    /// <summary>The permissions of each route, keyed by <c>METHOD /path</c> (<see cref="OperationPermissions.All"/>):
    /// on a write without a resource id in its path, a caller that holds none of the route's permissions in any
    /// environment is refused before the route runs (DEC-138, provisional). Null checks nothing here and leaves
    /// every check to the routes.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? OperationPermissions { get; init; }

    /// <summary>Appends a refusal of the API itself to the audit trail, in a transaction of its own (RF-020).</summary>
    public Action<AuditEntry>? Audit { get; init; }

    /// <summary>The login requests of each source address (DEC-112); null limits none.</summary>
    public ApiRateLimit? LoginLimit { get; init; }

    /// <summary>The authenticated requests of each person or service account (RF-017, DEC-112, DEC-146); null
    /// limits none.</summary>
    public ApiRateLimit? RequestLimit { get; init; }

    /// <summary>The clock of the deprecated routes' sunset dates (CA-017.5).</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;
}

/// <summary>The authenticated caller of a request: the person, its roles now, and the CSRF token of a browser
/// session (null for a bearer token).</summary>
/// <param name="UserId">The user's id.</param>
/// <param name="Username">The login name.</param>
/// <param name="DisplayName">The person's name.</param>
/// <param name="Roles">The role grants, read for this request.</param>
/// <param name="CsrfToken">The session's CSRF token; null for a bearer token.</param>
/// <param name="ExpiresAt">When the credential ends.</param>
/// <param name="Kind"><c>user</c> for a person, <c>service_account</c> for an external system's token, whose
/// <paramref name="Roles"/> are the token's scope (CA-019.5) and whose <paramref name="UserId"/> is the account's id.</param>
public sealed record ApiPrincipal(string UserId, string Username, string DisplayName, IReadOnlyList<RoleGrant> Roles, string? CsrfToken, DateTimeOffset ExpiresAt,
    string Kind = "user")
{
    /// <summary>The person's user id, or null for a service account (a run it triggers names no person).</summary>
    public string? PersonId => Kind == "user" ? UserId : null;
}

/// <summary>Marks an endpoint that answers without a credential: only the liveness and the login (API
/// specification, section 2.3; RNF-002).</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = false)]
public sealed class AnonymousApiAttribute : Attribute;

/// <summary>The caller of a request, once authenticated.</summary>
public static class ApiCaller
{
    private const string Key = "arp.caller";

    /// <summary>The session of the request; null on an anonymous endpoint.</summary>
    public static ApiPrincipal? Of(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Items.TryGetValue(Key, out var value) ? value as ApiPrincipal : null;
    }

    internal static void Set(HttpContext context, ApiPrincipal principal) => context.Items[Key] = principal;
}

/// <summary>The public HTTP API, version 1 (RF-017, DEC-80; API specification, section 2), on a Kestrel host of
/// its own in the core's process, over TLS 1.2 or later with the core's certificate (RNF-002). Conventions applied
/// to every route:
/// <list type="bullet">
/// <item>every route needs a credential, except the liveness and the login: without one it answers 401, also for
/// a path that does not exist, so the API's surface is not discoverable anonymously (RNF-002, CA-017.3);</item>
/// <item>a browser session sends unsafe methods with <c>X-CSRF-Token</c>; otherwise 403 <c>csrf.invalid</c>;</item>
/// <item>errors are RFC 9457 problems with a stable code and the correlation id, never a stack trace or an internal
/// path (CA-017.3);</item>
/// <item>every response carries <c>X-Correlation-Id</c>; a client may send its own;</item>
/// <item>in maintenance mode every route but the liveness answers 503 <c>core.maintenance</c> (ADR-013, rule 7).</item>
/// </list></summary>
public static partial class PublicApi
{
    /// <summary>The session cookie (API specification, section 2.3): host-only, Secure, HttpOnly, SameSite=Strict.</summary>
    public const string CookieName = "__Host-arp_session";

    /// <summary>The CSRF header.</summary>
    public const string CsrfHeader = "X-CSRF-Token";

    /// <summary>The correlation header.</summary>
    public const string CorrelationHeader = "X-Correlation-Id";

    /// <summary>The header of a refetch caused by an event notice: it does not renew the session (ADR-009).</summary>
    public const string BackgroundHeader = "X-Arp-Background";

    /// <summary>The prefix of every route.</summary>
    public const string Prefix = "/api/v1";

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex CorrelationPattern();

    /// <summary>Starts the API on <paramref name="endpoint"/> with <paramref name="certificate"/>.</summary>
    /// <param name="endpoint">Where it listens.</param>
    /// <param name="certificate">The core's TLS certificate, with its private key.</param>
    /// <param name="context">What the routes work on.</param>
    /// <param name="routes">Adds the routes of the other resources (flows, runs, logs, events).</param>
    /// <param name="cancellation">Cancels the start.</param>
    /// <returns>The started server; dispose it to stop.</returns>
    public static async Task<WebApplication> StartAsync(
        IPEndPoint endpoint, X509Certificate2 certificate, PublicApiContext context, Action<RouteGroupBuilder>? routes = null, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(context);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseShutdownTimeout(TimeSpan.FromSeconds(5));
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = 8 * 1024 * 1024;
            kestrel.Listen(endpoint, listen =>
            {
                listen.Protocols = HttpProtocols.Http1AndHttp2;
                listen.UseHttps(https =>
                {
                    https.ServerCertificate = certificate;
                    https.SslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13;
                });
            });
        });
        builder.Services.AddSingleton(context);
        var app = builder.Build();
        Build(app, context, routes);
        await app.StartAsync(cancellation).ConfigureAwait(false);
        return app;
    }

    /// <summary>The middleware and the routes, on <paramref name="app"/>; the tests use it on an in-memory host.</summary>
    public static void Build(WebApplication app, PublicApiContext context, Action<RouteGroupBuilder>? routes = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(context);
        app.Use(async (http, next) =>
        {
            var given = http.Request.Headers[CorrelationHeader].ToString();
            var correlation = CorrelationPattern().IsMatch(given) ? given : Guid.CreateVersion7().ToString();
            http.TraceIdentifier = correlation;
            http.Response.Headers[CorrelationHeader] = correlation;
            http.Response.Headers.XContentTypeOptions = "nosniff";
            http.Response.Headers.CacheControl = "no-store";
            // The browser's session carries no Authorization header; a bearer token or another client does (RF-020).
            var requestOrigin = new AuditOrigin(http.Request.Headers.Authorization.Count > 0 ? "api" : "ui", http.Connection.RemoteIpAddress?.ToString(),
                CorrelationId: correlation);
            using var origin = AuditOrigin.Enter(requestOrigin);
            // Every refusal by permission is recorded (CA-020.4): a route that refused without a record of its own
            // gets one here, with the operation, before the response leaves, so the client never sees the refusal
            // ahead of its record.
            http.Response.OnStarting(() =>
            {
                if (http.Items.TryGetValue(DeniedItem, out var reason) && !requestOrigin.DeniedRecorded && ApiCaller.Of(http) is { } refused)
                {
                    var operation = http.GetEndpoint() is RouteEndpoint { RoutePattern.RawText: { } route } && route.StartsWith(Prefix, StringComparison.Ordinal)
                        ? $"{http.Request.Method} {route[Prefix.Length..]}"
                        : http.Request.Method;
                    context.Audit?.Invoke(new AuditEntry(refused.Kind, refused.UserId, refused.Username, "authorization.denied", null, null, null, null,
                        requestOrigin.Source, "denied", correlation, new JsonObject
                        {
                            ["code"] = "permission.denied",
                            ["operation"] = operation,
                            ["reason"] = reason as string,
                        }.ToJsonString(), requestOrigin.Address));
                }

                return Task.CompletedTask;
            });
            try
            {
                await next(http).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException && !http.Response.HasStarted)
            {
                // Nothing of the exception leaves the core (CA-017.3).
                await Problem(http, 500, "internal", "Internal error", null).ConfigureAwait(false);
            }
        });
        app.UseRouting();
        app.Use(async (http, next) =>
        {
            if (!http.Request.Path.StartsWithSegments(Prefix, StringComparison.Ordinal))
            {
                await next(http).ConfigureAwait(false);
                return;
            }

            var anonymous = http.GetEndpoint()?.Metadata.GetMetadata<AnonymousApiAttribute>() is not null;
            // A deprecated route says so on every answer, and works until its published date (CA-017.5).
            if (http.GetEndpoint()?.Metadata.GetMetadata<ApiDeprecation>() is { } deprecation
                && !ApiDeprecation.Announce(http, deprecation, context.Clock.GetUtcNow()))
            {
                await Problem(http, 410, "route.retired", "This route was retired on its published date", null).ConfigureAwait(false);
                return;
            }

            if (context.Maintenance && !http.Request.Path.Equals(Prefix + "/health/live", StringComparison.Ordinal))
            {
                http.Response.Headers.RetryAfter = "60";
                await Problem(http, 503, "core.maintenance", "The core is in maintenance mode", null).ConfigureAwait(false);
                return;
            }

            // Before the password is hashed: five a minute per address across both logins (DEC-112).
            if (anonymous && context.LoginLimit is { } login && HttpMethods.IsPost(http.Request.Method)
                && (http.Request.Path.Equals(Prefix + "/session", StringComparison.Ordinal) || http.Request.Path.Equals(Prefix + "/tokens", StringComparison.Ordinal))
                && !await Admit(http, context, login, "login", http.Connection.RemoteIpAddress?.ToString() ?? "unknown", null).ConfigureAwait(false))
            {
                return;
            }

            if (!anonymous)
            {
                var authorization = http.Request.Headers.Authorization.ToString();
                if (authorization.StartsWith("Bearer ", StringComparison.Ordinal))
                {
                    // CLI and external systems: no cookie, so no CSRF (Q-AP.12).
                    var token = authorization["Bearer ".Length..].Trim();
                    if (context.Authentication.PersonToken(token) is { } bearer)
                    {
                        ApiCaller.Set(http, Principal(bearer, context));
                    }
                    else if (context.ServiceAccounts?.Authenticate(token) is { } service)
                    {
                        // A service account has no role: its token's scope is all it may do (CA-019.5), and its
                        // records name it as a service account (RF-020).
                        ApiCaller.Set(http, new ApiPrincipal(service.AccountId, service.Name, service.Name, service.Scopes, null, service.ExpiresAt, "service_account"));
                        using var account = AuditOrigin.Enter((AuditOrigin.Current ?? new AuditOrigin("api", null)) with { ServiceAccountId = service.AccountId });
                        await Continue(http, next, context).ConfigureAwait(false);
                        return;
                    }
                    else
                    {
                        await Problem(http, 401, "auth.invalid_credentials", "Authentication required", null).ConfigureAwait(false);
                        return;
                    }
                }
                else
                {
                    var cookie = http.Request.Cookies[CookieName];
                    var renew = http.Request.Headers[BackgroundHeader] != "1"
                        && !http.Request.Headers.Accept.ToString().Contains("text/event-stream", StringComparison.Ordinal);
                    if (cookie is null || context.Authentication.Session(cookie, renew) is not { } principal)
                    {
                        await Problem(http, 401, cookie is null ? "auth.required" : "auth.session_expired", "Authentication required", null).ConfigureAwait(false);
                        return;
                    }

                    if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method) && !HttpMethods.IsOptions(http.Request.Method)
                        && !LocalAuthentication.ValidCsrf(cookie, http.Request.Headers[CsrfHeader].ToString()))
                    {
                        await Problem(http, 403, "csrf.invalid", "The CSRF token is missing or wrong", null).ConfigureAwait(false);
                        return;
                    }

                    ApiCaller.Set(http, Principal(principal, context));
                }
            }

            await Continue(http, next, context).ConfigureAwait(false);
        });

        var api = app.MapGroup(Prefix);
        api.MapGet("/health/live", () => Results.Json(new { status = "live" }, Json)).WithMetadata(new AnonymousApiAttribute());
        api.MapPost("/session", Task<IResult> (HttpContext http) => Login(http, context)).WithMetadata(new AnonymousApiAttribute());
        api.MapGet("/session", (HttpContext http) =>
        {
            var caller = ApiCaller.Of(http)!;
            return Results.Json(SessionBody(caller, context.Authentication.SessionIdle, caller.PersonId is { } person ? context.Authentication.SecondFactorState(person) : null), Json);
        });
        api.MapDelete("/session", (HttpContext http) =>
        {
            if (http.Request.Cookies[CookieName] is { } cookie)
            {
                context.Authentication.Logout(cookie);
            }

            http.Response.Cookies.Delete(CookieName, CookieOptions(DateTimeOffset.UnixEpoch));
            return Results.NoContent();
        });
        api.MapPost("/session/password", Task<IResult> (HttpContext http) => ChangePassword(http, context));
        api.MapPost("/session/second-factor", Task<IResult> (HttpContext http) => StartSecondFactor(http, context));
        api.MapPost("/session/second-factor/confirm", Task<IResult> (HttpContext http) => ConfirmSecondFactor(http, context));
        api.MapPost("/session/second-factor/disable", Task<IResult> (HttpContext http) => DisableSecondFactor(http, context));
        api.MapPost("/tokens", Task<IResult> (HttpContext http) => IssueToken(http, context)).WithMetadata(new AnonymousApiAttribute());
        api.MapDelete("/tokens/{tokenId}", (HttpContext http, string tokenId) =>
            context.Authentication.RevokePersonToken(ApiCaller.Of(http)!.UserId, tokenId)
                ? Results.NoContent()
                : ProblemResult(http, 404, "resource.not_found", "Not found", null));
        api.MapGet("/installation", () =>
        {
            var installation = context.Installation();
            return Results.Json(new
            {
                name = installation?.Name,
                mode = installation?.Mode,
                environments = installation?.Environments.Select(e => e.Name).ToArray() ?? [],
                apiVersion = "v1",
                productVersion = context.ProductVersion,
            }, Json);
        });
        routes?.Invoke(api);
        WebUi.Map(app, context.WebRoot);
    }

    private static async Task<IResult> Login(HttpContext http, PublicApiContext context)
    {
        var (username, password, otp) = await Credentials(http).ConfigureAwait(false);
        if (username is null || password is null)
        {
            return ProblemResult(http, 422, "validation.failed", "username and password are required", null);
        }

        var chars = password.ToCharArray();
        LoginResult result;
        try
        {
            result = context.Authentication.Login(username, chars, code: otp);
        }
        finally
        {
            Array.Clear(chars);
        }

        if (result.User is null)
        {
            return result.Error switch
            {
                "auth.account_locked" => ProblemResult(http, 423, "auth.account_locked", "The account is locked", null),
                // The directory did not answer (CA-019.9): local accounts keep logging in.
                "auth.directory_unavailable" => ProblemResult(http, 503, "auth.directory_unavailable", "The directory is unavailable", null),
                // The password was right; the code of the second factor is missing (DEC-144).
                "auth.second_factor_required" => ProblemResult(http, 401, "auth.second_factor_required", "The code of the second factor is required", null),
                _ => ProblemResult(http, 401, "auth.invalid_credentials", "Invalid user name or password", null),
            };
        }

        http.Response.Cookies.Append(CookieName, result.Credential!, CookieOptions(null));
        return Results.Json(SessionBody(new ApiPrincipal(result.User.Id, result.User.Username, result.User.DisplayName, context.Roles.Of(result.User.Id),
            result.CsrfToken, result.ExpiresAt!.Value), context.Authentication.SessionIdle), Json);
    }

    /// <summary><c>POST /tokens</c>: the CLI logs in (API specification, section 2.3; Q-AP.5).</summary>
    private static async Task<IResult> IssueToken(HttpContext http, PublicApiContext context)
    {
        var (username, password, otp) = await Credentials(http).ConfigureAwait(false);
        if (username is null || password is null)
        {
            return ProblemResult(http, 422, "validation.failed", "username and password are required", null);
        }

        var chars = password.ToCharArray();
        LoginResult result;
        try
        {
            result = context.Authentication.Login(username, chars, personToken: true, code: otp);
        }
        finally
        {
            Array.Clear(chars);
        }

        if (result.User is null)
        {
            return result.Error switch
            {
                "auth.account_locked" => ProblemResult(http, 423, "auth.account_locked", "The account is locked", null),
                // The directory did not answer (CA-019.9): local accounts keep logging in.
                "auth.directory_unavailable" => ProblemResult(http, 503, "auth.directory_unavailable", "The directory is unavailable", null),
                // The password was right; the code of the second factor is missing (DEC-144).
                "auth.second_factor_required" => ProblemResult(http, 401, "auth.second_factor_required", "The code of the second factor is required", null),
                _ => ProblemResult(http, 401, "auth.invalid_credentials", "Invalid user name or password", null),
            };
        }

        return Results.Json(new
        {
            id = context.Authentication.PersonTokenId(result.Credential!),
            token = result.Credential,
            expiresAt = result.ExpiresAt!.Value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
        }, Json);
    }

    /// <summary>The caller changes its own local password (RF-019): every session and person token of the user is
    /// revoked with the change, this one included, so the caller logs in again. Neither password is ever logged.</summary>
    private static async Task<IResult> ChangePassword(HttpContext http, PublicApiContext context)
    {
        var caller = ApiCaller.Of(http)!;
        JsonObject? body;
        try
        {
            body = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted).ConfigureAwait(false) as JsonObject;
        }
        catch (JsonException)
        {
            body = null;
        }

        var current = body?["currentPassword"] is JsonValue c && c.TryGetValue<string>(out var given) ? given : null;
        var replacement = body?["newPassword"] is JsonValue n && n.TryGetValue<string>(out var chosen) ? chosen : null;
        if (current is null || replacement is null || current.Length > PasswordHasher.MaximumLength || replacement.Length > PasswordHasher.MaximumLength)
        {
            return ProblemResult(http, 422, "validation.failed", "The request is invalid", "currentPassword and newPassword are required");
        }

        if (caller.PersonId is null)
        {
            return ProblemResult(http, 403, "auth.local_user_required", "Only a local user changes its password here", null);
        }

        switch (context.Authentication.ChangePassword(caller.UserId, current, replacement))
        {
            case null:
                http.Response.Cookies.Delete(CookieName, CookieOptions(DateTimeOffset.UnixEpoch));
                return Results.NoContent();
            case "auth.local_user_required":
                return ProblemResult(http, 403, "auth.local_user_required", "Only a local user changes its password here", null);
            case "auth.password_policy":
                return ProblemResult(http, 422, "auth.password_policy", "The new password does not meet the policy", PasswordHasher.Problem(replacement));
            default:
                return ProblemResult(http, 403, "auth.invalid_credentials", "The current password is wrong", null);
        }
    }

    /// <summary><c>POST /session/second-factor</c>: the caller starts enrolling its second factor with its password
    /// (RF-019, DEC-144). The secret is answered once, as Base32 and as an <c>otpauth</c> URI for the authenticator,
    /// and is never shown again; it waits for its first code.</summary>
    private static async Task<IResult> StartSecondFactor(HttpContext http, PublicApiContext context)
    {
        var caller = ApiCaller.Of(http)!;
        var body = await JsonBody(http).ConfigureAwait(false);
        if (Text(body, "password", PasswordHasher.MaximumLength) is not { } password)
        {
            return ProblemResult(http, 422, "validation.failed", "The request is invalid", "password is required");
        }

        if (caller.PersonId is null)
        {
            return ProblemResult(http, 403, "auth.local_user_required", "Only a local user has a second factor here", null);
        }

        var chars = password.ToCharArray();
        (byte[]? Secret, string? Error) started;
        try
        {
            started = context.Authentication.StartSecondFactor(caller.UserId, chars);
        }
        finally
        {
            Array.Clear(chars);
        }

        if (started.Secret is not { } secret)
        {
            return SecondFactorProblem(http, started.Error);
        }

        try
        {
            var encoded = Base32(secret);
            var label = Uri.EscapeDataString($"AutomatRPA:{caller.Username}");
            return Results.Json(new
            {
                secret = encoded,
                uri = $"otpauth://totp/{label}?secret={encoded}&issuer=AutomatRPA&algorithm=SHA1&digits=6&period=30",
            }, Json);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(secret);
        }
    }

    /// <summary><c>POST /session/second-factor/confirm</c>: the first code turns the pending second factor on.</summary>
    private static async Task<IResult> ConfirmSecondFactor(HttpContext http, PublicApiContext context)
    {
        var caller = ApiCaller.Of(http)!;
        var body = await JsonBody(http).ConfigureAwait(false);
        if (Text(body, "otp", 16) is not { } code)
        {
            return ProblemResult(http, 422, "validation.failed", "The request is invalid", "otp is required");
        }

        return caller.PersonId is null
            ? ProblemResult(http, 403, "auth.local_user_required", "Only a local user has a second factor here", null)
            : context.Authentication.ConfirmSecondFactor(caller.UserId, code) is { } error ? SecondFactorProblem(http, error) : Results.NoContent();
    }

    /// <summary><c>POST /session/second-factor/disable</c>: the caller turns its second factor off with its
    /// password and a code of the moment.</summary>
    private static async Task<IResult> DisableSecondFactor(HttpContext http, PublicApiContext context)
    {
        var caller = ApiCaller.Of(http)!;
        var body = await JsonBody(http).ConfigureAwait(false);
        if (Text(body, "password", PasswordHasher.MaximumLength) is not { } password)
        {
            return ProblemResult(http, 422, "validation.failed", "The request is invalid", "password is required");
        }

        if (caller.PersonId is null)
        {
            return ProblemResult(http, 403, "auth.local_user_required", "Only a local user has a second factor here", null);
        }

        var chars = password.ToCharArray();
        try
        {
            return context.Authentication.DisableSecondFactor(caller.UserId, chars, Text(body, "otp", 16)) is { } error
                ? SecondFactorProblem(http, error)
                : Results.NoContent();
        }
        finally
        {
            Array.Clear(chars);
        }
    }

    private static IResult SecondFactorProblem(HttpContext http, string? error) => error switch
    {
        "auth.local_user_required" => ProblemResult(http, 403, error, "Only a local user has a second factor here", null),
        "auth.invalid_credentials" => ProblemResult(http, 403, error, "The password is wrong", null),
        "auth.second_factor_invalid" => ProblemResult(http, 422, error, "The code is not the code of the moment", null),
        "auth.second_factor_unavailable" => ProblemResult(http, 503, error, "The vault is not open", null),
        _ => ProblemResult(http, 409, error ?? "conflict", "The second factor is not in a state that allows this", null),
    };

    private static async Task<JsonObject?> JsonBody(HttpContext http)
    {
        try
        {
            return await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted).ConfigureAwait(false) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonObject? body, string name, int maxLength) =>
        body?[name] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length is > 0 && text.Length <= maxLength ? text : null;

    // RFC 4648 Base32 without padding, the form of the otpauth URIs.
    private static string Base32(ReadOnlySpan<byte> data)
    {
        const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var output = new System.Text.StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                output.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }

        if (bits > 0)
        {
            output.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        }

        return output.ToString();
    }

    private static async Task<(string? Username, string? Password, string? Otp)> Credentials(HttpContext http)
    {
        JsonObject? body;
        try
        {
            body = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted).ConfigureAwait(false) as JsonObject;
        }
        catch (JsonException)
        {
            body = null;
        }

        var username = body?["username"] is JsonValue u && u.TryGetValue<string>(out var name) ? name : null;
        var password = body?["password"] is JsonValue p && p.TryGetValue<string>(out var text) ? text : null;
        // The code of the second factor (DEC-144): only its six digits are looked at, anything else is no code.
        var otp = body?["otp"] is JsonValue o && o.TryGetValue<string>(out var given) && given.Length <= 16 ? given : null;
        return username is null || password is null || username.Length > 64 || password.Length > PasswordHasher.MaximumLength
            ? (null, null, null)
            : (username, password, otp);
    }

    /// <summary>Counts the request against <paramref name="limit"/>; when refused, answers 429 <c>rate.limited</c> with
    /// <c>Retry-After</c> and audits the first refusal of the key in the window (<c>rate.denied</c>).</summary>
    private static async Task<bool> Admit(HttpContext http, PublicApiContext context, ApiRateLimit limit, string policy, string key, ApiPrincipal? caller)
    {
        var decision = limit.Acquire(key);
        if (decision.Allowed)
        {
            return true;
        }

        if (decision.FirstRefusal)
        {
            context.Audit?.Invoke(new AuditEntry(caller?.Kind ?? "user", caller?.UserId, caller?.Username ?? "anonymous", "rate.denied", null, null, null, null,
                AuditOrigin.Current?.Source ?? "api", "denied", http.TraceIdentifier, new JsonObject
                {
                    ["policy"] = policy,
                    ["retry_after"] = decision.RetryAfterSeconds,
                }.ToJsonString(), http.Connection.RemoteIpAddress?.ToString()));
        }

        http.Response.Headers.RetryAfter = decision.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await Problem(http, 429, "rate.limited", "Too many requests", null).ConfigureAwait(false);
        return false;
    }

    private static async Task Continue(HttpContext http, RequestDelegate next, PublicApiContext context)
    {
        // RF-017: the traffic of one identity, whatever credential it uses (DEC-112).
        if (ApiCaller.Of(http) is { } identity && context.RequestLimit is { } requests
            && !await Admit(http, context, requests, "requests", identity.Kind + ":" + identity.UserId, identity).ConfigureAwait(false))
        {
            return;
        }

        if (http.GetEndpoint() is not { } endpoint)
        {
            await Problem(http, 404, "resource.not_found", "Not found", null).ConfigureAwait(false);
            return;
        }

        // DEC-138: a write that names no resource in its path (a creation, a validation, a setting), from a caller
        // with none of the route's permissions anywhere, is refused before the body is read, so the answer is the
        // same for every body. A list keeps filtering what the caller sees, and a route of one resource keeps rule
        // 4 of section 2.4: out of reach is 404, before 403.
        if (ApiCaller.Of(http) is { } caller && context.OperationPermissions is { } permissions && !HttpMethods.IsGet(http.Request.Method)
            && endpoint is RouteEndpoint { RoutePattern.RawText: { } pattern } && pattern.StartsWith(Prefix, StringComparison.Ordinal)
            && !pattern.Contains('{', StringComparison.Ordinal)
            && permissions.TryGetValue($"{http.Request.Method} {pattern[Prefix.Length..]}", out var needed)
            && !needed.Any(permission => HoldsAnywhere(caller, permission)))
        {
            context.Audit?.Invoke(new AuditEntry("user", caller.UserId, caller.Username, "authorization.denied", null, null, null, null, "api", "denied",
                http.TraceIdentifier, new JsonObject
                {
                    ["code"] = "permission.denied",
                    ["permission"] = needed[0],
                    ["operation"] = $"{http.Request.Method} {pattern[Prefix.Length..]}",
                }.ToJsonString()));
            await Problem(http, 403, "permission.denied", "The caller does not have the permission", null).ConfigureAwait(false);
            return;
        }

        await next(http).ConfigureAwait(false);
    }

    /// <summary>Whether one of the caller's grants allows <paramref name="permission"/> somewhere: in the grant's
    /// own environment, folder and flow, a run the caller triggered counting for <c>run.control</c>.</summary>
    private static bool HoldsAnywhere(ApiPrincipal caller, string permission) =>
        caller.Roles.Any(grant => Permissions.Allows([grant], permission, grant.EnvironmentId, grant.FolderId, triggeredByCaller: true, flowId: grant.FlowId));

    private static CookieOptions CookieOptions(DateTimeOffset? expires) => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Strict,
        Path = "/",
        IsEssential = true,
        Expires = expires,
    };

    private static ApiPrincipal Principal(AuthenticatedCredential credential, PublicApiContext context) => new(
        credential.User.Id, credential.User.Username, credential.User.DisplayName, context.Roles.Of(credential.User.Id), credential.CsrfToken, credential.ExpiresAt);

    private static object SessionBody(ApiPrincipal principal, TimeSpan idle, string? secondFactor = null) => new
    {
        user = new { id = principal.UserId, username = principal.Username, displayName = principal.DisplayName },
        roles = principal.Roles.Select(r => new { role = r.Role, environment = r.Environment, folderId = r.FolderId }).ToArray(),
        csrfToken = principal.CsrfToken,
        expiresAt = principal.ExpiresAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
        // The idle time after which the session ends, so the interface warns before it does (WCAG 2.2.1, DEC-158).
        idleTimeoutMs = (long)idle.TotalMilliseconds,
        // none, pending or active for a local person; null for a directory person (DEC-144).
        secondFactor,
    };

    /// <summary>An RFC 9457 problem as a result.</summary>
    public static IResult ProblemResult(HttpContext http, int status, string code, string title, string? detail, JsonArray? errors = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        MarkDenied(http, code, detail);
        return Results.Content(ProblemJson(http, status, code, title, detail, errors), "application/problem+json", null, status);
    }

    /// <summary>Writes an RFC 9457 problem.</summary>
    public static Task Problem(HttpContext http, int status, string code, string title, string? detail)
    {
        ArgumentNullException.ThrowIfNull(http);
        MarkDenied(http, code, detail);
        http.Response.StatusCode = status;
        http.Response.ContentType = "application/problem+json";
        return http.Response.WriteAsync(ProblemJson(http, status, code, title, detail, null), http.RequestAborted);
    }

    // The item that marks a request refused by permission, for its audit record (CA-020.4).
    private const string DeniedItem = "automatrpa.denied";

    private static void MarkDenied(HttpContext http, string code, string? detail)
    {
        if (code == "permission.denied")
        {
            http.Items[DeniedItem] = detail;
        }
    }

    private static string ProblemJson(HttpContext http, int status, string code, string title, string? detail, JsonArray? errors)
    {
        var problem = new JsonObject
        {
            ["type"] = "urn:automatrpa:problem:" + code,
            ["title"] = title,
            ["status"] = status,
            ["code"] = code,
            ["correlationId"] = http.TraceIdentifier,
        };
        if (detail is not null)
        {
            problem["detail"] = detail;
        }

        if (errors is not null)
        {
            problem["errors"] = errors;
        }

        return problem.ToJsonString();
    }
}
