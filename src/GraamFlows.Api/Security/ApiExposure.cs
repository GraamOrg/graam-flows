using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Cors.Infrastructure;

namespace GraamFlows.Api.Security;

/// <summary>
///     Who can reach the API. A waterfall request's formulas are compiled and run as C# in this process,
///     so anyone who can send one runs code here. The API therefore listens on loopback unless told
///     otherwise, and it will not listen anywhere else without a token unless that is asked for by name:
///     <list type="bullet">
///         <item><c>BIND_ADDRESS</c>: the address to listen on (default <c>127.0.0.1</c>).</item>
///         <item>
///             <c>GRAAMFLOWS_API_TOKEN</c>: when set, every route but <c>/health</c> and <c>/swagger</c>
///             needs <c>Authorization: Bearer &lt;token&gt;</c>.
///         </item>
///         <item>
///             <c>GRAAMFLOWS_ALLOW_UNAUTHENTICATED=true</c>: listen on a non-loopback address with no token,
///             for a container whose port is published only to the host's loopback.
///         </item>
///         <item>
///             <c>CORS_ALLOWED_ORIGINS</c>: comma-separated origins a browser may call from. With none, only
///             Development allows every origin.
///         </item>
///     </list>
/// </summary>
public static class ApiExposure
{
    public const string BindAddressKey = "BIND_ADDRESS";
    public const string TokenKey = "GRAAMFLOWS_API_TOKEN";
    public const string AllowUnauthenticatedKey = "GRAAMFLOWS_ALLOW_UNAUTHENTICATED";
    public const string CorsOriginsKey = "CORS_ALLOWED_ORIGINS";
    public const string DefaultBindAddress = "127.0.0.1";

    /// <summary>The address to listen on: <c>BIND_ADDRESS</c>, or loopback.</summary>
    public static string BindAddress(IConfiguration config)
    {
        var configured = config[BindAddressKey];
        return string.IsNullOrWhiteSpace(configured) ? DefaultBindAddress : configured.Trim();
    }

    /// <summary>The API token, or null when none is set.</summary>
    public static string? Token(IConfiguration config)
    {
        var token = config[TokenKey];
        return string.IsNullOrWhiteSpace(token) ? null : token.Trim();
    }

    /// <summary>True when <paramref name="address" /> is reachable only from this machine.</summary>
    public static bool IsLoopback(string address)
    {
        if (string.Equals(address, "localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        return IPAddress.TryParse(address.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip);
    }

    /// <summary>
    ///     Refuses to serve on a non-loopback address with no token, unless
    ///     <c>GRAAMFLOWS_ALLOW_UNAUTHENTICATED</c> says so.
    /// </summary>
    public static void EnsureSafeToServe(IConfiguration config)
    {
        var address = BindAddress(config);
        if (IsLoopback(address) || Token(config) != null)
            return;
        if (bool.TryParse(config[AllowUnauthenticatedKey], out var allowed) && allowed)
            return;

        throw new InvalidOperationException(
            $"{BindAddressKey}={address} would let anyone who can reach this port run code in the API: " +
            $"waterfall formulas are compiled and run here. Set {TokenKey} to require a bearer token, " +
            $"bind to {DefaultBindAddress}, or set {AllowUnauthenticatedKey}=true if the port is published " +
            "only to this host's loopback (docker run -p 127.0.0.1:5200:5200).");
    }

    /// <summary>
    ///     The default CORS policy: the origins <c>CORS_ALLOWED_ORIGINS</c> lists; with none, every origin
    ///     in Development and no cross-origin calls elsewhere.
    /// </summary>
    public static void ConfigureCors(CorsOptions options, IConfiguration config, IHostEnvironment env)
    {
        var origins = (config[CorsOriginsKey] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (origins.Length > 0)
            options.AddDefaultPolicy(p => p.WithOrigins(origins).AllowAnyMethod().AllowAnyHeader());
        else if (env.IsDevelopment())
            options.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader());
    }

    /// <summary>
    ///     When a token is set, answers 401 to any request but <c>/health</c> and <c>/swagger</c> that does
    ///     not carry it as <c>Authorization: Bearer &lt;token&gt;</c>.
    /// </summary>
    public static IApplicationBuilder UseApiToken(this IApplicationBuilder app, IConfiguration config)
    {
        var token = Token(config);
        if (token == null)
            return app;

        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return app.Use(async (context, next) =>
        {
            var path = context.Request.Path;
            // A browser's CORS preflight carries no token: UseCors, ahead of this, answers the ones
            // the policy allows.
            if (path.StartsWithSegments("/health") || path.StartsWithSegments("/swagger"))
            {
                await next();
                return;
            }

            if (!Presented(context.Request.Headers.Authorization.ToString(), expected))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers.WWWAuthenticate = "Bearer";
                await context.Response.WriteAsJsonAsync(new
                {
                    error = "This API needs 'Authorization: Bearer <token>' with the token it was started with."
                });
                return;
            }

            await next();
        });
    }

    private static bool Presented(string header, byte[] expected)
    {
        const string scheme = "Bearer ";
        if (!header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            return false;
        var presented = SHA256.HashData(Encoding.UTF8.GetBytes(header[scheme.Length..].Trim()));
        return CryptographicOperations.FixedTimeEquals(presented, expected);
    }
}
