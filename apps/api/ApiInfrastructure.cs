using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.RateLimiting;
using Mcop.Application;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Api;

public static class HttpContextExtensions
{
    public static string GetCorrelationId(this HttpContext context) =>
        context.Items[CorrelationMiddleware.ItemKey]?.ToString()
        ?? Guid.NewGuid().ToString("N");
}

/// <summary>
/// Alle rate-limitpartities zijn gebonden aan het client-IP. Bereikt een request
/// de API met een loopbackadres en zonder bewijs dat de forwarded-headers zijn
/// verwerkt, dan valt iedere bezoeker in dezelfde partitie: het loginbeleid van
/// vijf pogingen per kwartier wordt dan een gedeelde lockout. Dat mag niet stil
/// gebeuren, dus deze middleware maakt de conditie eenmalig zichtbaar.
/// </summary>
public sealed class ForwardedClientDiagnosticsMiddleware(
    RequestDelegate next,
    ILogger<ForwardedClientDiagnosticsMiddleware> logger)
{
    private int warned;

    public Task InvokeAsync(HttpContext context)
    {
        if (Interlocked.CompareExchange(ref warned, 1, 0) == 0
            && context.Connection.RemoteIpAddress is { } remote
            && IPAddress.IsLoopback(remote)
            && !context.Request.Headers.ContainsKey("X-Original-For"))
        {
            logger.LogWarning(
                "Requests arrive from loopback without processed forwarded headers. Rate limiting "
                + "partitions on the client address, so every visitor shares one budget. Configure the "
                + "reverse proxy to send X-Forwarded-For and list its address in MCOP_TRUSTED_PROXY_IPS.");
        }

        return next(context);
    }
}

public sealed class CorrelationMiddleware(
    RequestDelegate next,
    ILogger<CorrelationMiddleware> logger)
{
    public const string ItemKey = "mcop.correlationId";

    public async Task InvokeAsync(HttpContext context)
    {
        var supplied = context.Request.Headers["X-Correlation-ID"].ToString();
        var correlationId = supplied.Length is >= 8 and <= 128
            && supplied.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
                ? supplied
                : Guid.NewGuid().ToString("N");
        context.Items[ItemKey] = correlationId;
        context.Response.Headers["X-Correlation-ID"] = correlationId;
        using (logger.BeginScope(new Dictionary<string, object?>
               {
                   ["correlationId"] = correlationId,
                   ["requestMethod"] = context.Request.Method,
                   ["requestPath"] = context.Request.Path.Value
               }))
        {
            await next(context);
        }
    }
}

public sealed class SecurityHeadersMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        context.Response.OnStarting(() =>
        {
            context.Response.Headers["Content-Security-Policy"] =
                "default-src 'self'; base-uri 'none'; frame-ancestors 'none'; object-src 'none'; form-action 'self'";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["X-Frame-Options"] = "DENY";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
            context.Response.Headers["Cross-Origin-Opener-Policy"] = "same-origin";
            context.Response.Headers["X-Permitted-Cross-Domain-Policies"] = "none";
            if (context.Request.IsHttps)
            {
                context.Response.Headers["Strict-Transport-Security"] = "max-age=31536000";
            }
            // Elk API-antwoord draagt tenantgescopeerde gegevens; caching is
            // daarom de uitzondering en no-store de default. Een endpoint dat
            // bewust een eigen Cache-Control zet, houdt die.
            if ((context.Request.Path.StartsWithSegments("/api/v1")
                    || context.Request.Path.StartsWithSegments("/internal/v1"))
                && !context.Response.Headers.ContainsKey("Cache-Control"))
            {
                context.Response.Headers["Cache-Control"] = "no-store";
            }

            if (context.Request.Path.StartsWithSegments("/api/v1/setup")
                || context.Request.Path.StartsWithSegments("/api/v1/auth")
                || context.Request.Path == "/api/v1/session")
            {
                context.Response.Headers["Pragma"] = "no-cache";
            }
            return Task.CompletedTask;
        });
        await next(context);
    }
}

public static class PublicOriginRouting
{
    public static Uri? Parse(string? configuredOrigin)
    {
        if (!Uri.TryCreate(configuredOrigin?.Trim(), UriKind.Absolute, out var origin)
            || (origin.Scheme != Uri.UriSchemeHttps && origin.Scheme != Uri.UriSchemeHttp)
            || !string.IsNullOrEmpty(origin.UserInfo)
            || origin.AbsolutePath != "/"
            || !string.IsNullOrEmpty(origin.Query)
            || !string.IsNullOrEmpty(origin.Fragment))
        {
            return null;
        }

        return origin;
    }

    public static bool Matches(HttpRequest request, Uri publicOrigin)
    {
        var requestPort = request.Host.Port ?? DefaultPort(request.Scheme);
        var publicPort = publicOrigin.IsDefaultPort
            ? DefaultPort(publicOrigin.Scheme)
            : publicOrigin.Port;
        return string.Equals(request.Scheme, publicOrigin.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(request.Host.Host, publicOrigin.Host, StringComparison.OrdinalIgnoreCase)
            && requestPort == publicPort;
    }

    public static string BuildCanonicalRequestUri(HttpRequest request, Uri publicOrigin)
    {
        var path = request.PathBase.Add(request.Path).ToUriComponent();
        if (string.IsNullOrEmpty(path))
        {
            path = "/";
        }

        return publicOrigin.GetLeftPart(UriPartial.Authority)
            + path
            + request.QueryString.ToUriComponent();
    }

    public static string BuildPath(Uri publicOrigin, string path) =>
        new Uri(publicOrigin, path).AbsoluteUri;

    private static int DefaultPort(string scheme) =>
        string.Equals(scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            ? 443
            : 80;
}

public sealed class PublicOriginSecurityMiddleware(
    RequestDelegate next,
    IConfiguration configuration)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var publicRequest = !context.Request.Path.StartsWithSegments("/internal")
            && !context.Request.Path.StartsWithSegments("/health");
        if (!publicRequest)
        {
            await next(context);
            return;
        }

        var profile = configuration["MCOP_PROFILE"] ?? "mock";
        var live = !string.Equals(profile, "mock", StringComparison.OrdinalIgnoreCase);
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var publicOrigin = PublicOriginRouting.Parse(configuration["MCOP_PUBLIC_ORIGIN"]);
        if (publicOrigin is not null)
        {
            allowed.Add(publicOrigin.Host);
        }
        foreach (var value in (configuration["MCOP_ALLOWED_HOSTS"] ?? string.Empty)
                     .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            allowed.Add(value);
        }
        if (!live)
        {
            allowed.Add("localhost");
            allowed.Add("127.0.0.1");
            allowed.Add("::1");
        }

        if (allowed.Count == 0 || !allowed.Contains(context.Request.Host.Host))
        {
            throw new McopProblemException(
                400,
                "request.hostRejected",
                "Host geweigerd",
                "De requesthost staat niet in de expliciete deploymentallowlist.");
        }

        var canonicalLoginRequest = (HttpMethods.IsGet(context.Request.Method)
                || HttpMethods.IsHead(context.Request.Method))
            && context.Request.Path == "/api/v1/auth/login";
        if (canonicalLoginRequest
            && publicOrigin is not null
            && !PublicOriginRouting.Matches(context.Request, publicOrigin))
        {
            context.Response.StatusCode = StatusCodes.Status308PermanentRedirect;
            context.Response.Headers.Location =
                PublicOriginRouting.BuildCanonicalRequestUri(context.Request, publicOrigin);
            return;
        }

        if (live && !context.Request.IsHttps)
        {
            throw new McopProblemException(
                426,
                "transport.httpsRequired",
                "HTTPS vereist",
                "Publiceer de live installatie uitsluitend via een vertrouwde TLS-reverse proxy.");
        }

        if (live
            && publicOrigin is not null
            && !PublicOriginRouting.Matches(context.Request, publicOrigin))
        {
            throw new McopProblemException(
                400,
                "request.originRejected",
                "Publieke origin geweigerd",
                "Gebruik de canonieke MCOP-origin. Alleen de login-ingang wordt veilig naar die origin doorgestuurd.");
        }

        await next(context);
    }
}

public sealed class ProblemResponseMiddleware(
    RequestDelegate next,
    ILogger<ProblemResponseMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (McopProblemException exception)
        {
            await WriteProblemAsync(
                context,
                exception.Status,
                exception.Code,
                exception.Title,
                exception.Detail,
                exception.Extensions);
        }
        catch (BadHttpRequestException exception)
        {
            await WriteProblemAsync(
                context,
                400,
                "request.invalid",
                "Ongeldig verzoek",
                exception.Message,
                null);
        }
        catch (Exception exception) when (DatabaseConflictPolicy.IsTransientConflict(exception))
        {
            // Een serialisatieconflict dat de bounded retry overleeft is puur
            // gelijktijdigheid: de bewerking is niet uitgevoerd en mag opnieuw.
            logger.LogWarning(
                exception,
                "Database conflict survived the bounded retry for correlation {CorrelationId}",
                context.GetCorrelationId());
            context.Response.Headers.RetryAfter = "1";
            await WriteProblemAsync(
                context,
                503,
                "database.conflictRetryable",
                "Gelijktijdige wijziging",
                "Een andere bewerking wijzigde dezelfde gegevens. Er is niets gewijzigd; probeer het opnieuw.",
                null);
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "Unhandled request failure with correlation {CorrelationId}",
                context.GetCorrelationId());
            await WriteProblemAsync(
                context,
                500,
                "internal.unexpected",
                "Onverwachte platformfout",
                "De bewerking kon niet veilig worden afgerond.",
                null);
        }
    }

    private static async Task WriteProblemAsync(
        HttpContext context,
        int status,
        string code,
        string title,
        string detail,
        IReadOnlyDictionary<string, object?>? extensions)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        context.Response.StatusCode = status;
        context.Response.ContentType = "application/problem+json";
        var body = new Dictionary<string, object?>
        {
            ["type"] = $"https://mcop.example/problems/{code}",
            ["title"] = title,
            ["status"] = status,
            ["code"] = code,
            ["detail"] = detail,
            ["correlationId"] = context.GetCorrelationId()
        };
        if (extensions is not null && extensions.TryGetValue("recoveryActions", out var recoveryActions))
        {
            body["recoveryActions"] = recoveryActions;
        }

        await context.Response.WriteAsJsonAsync(body);
    }
}

public sealed class MockAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IConfiguration configuration)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "MCOP-MockSession";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var enabled = string.Equals(
                configuration["MCOP_PROFILE"],
                "mock",
                StringComparison.OrdinalIgnoreCase)
            && bool.TryParse(configuration["MCOP_ALLOW_MOCK_AUTH"], out var allow)
            && allow;
        if (!enabled)
        {
            return Task.FromResult(AuthenticateResult.Fail("No production authentication provider configured."));
        }

        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, McopConstants.MockActorId.ToString("D")),
            new Claim(ClaimTypes.Name, "Alex Admin"),
            new Claim(ClaimTypes.Email, "alex.admin@northwind.example"),
            new Claim(ClaimTypes.Role, McopConstants.CloudAdministratorRole),
            new Claim(ClaimTypes.Role, McopConstants.PlatformAdministratorRole),
            new Claim("mcop_directory_external_id", McopConstants.MockActorDirectoryExternalId),
            new Claim(PlatformAuthenticationDefaults.SessionIdClaim, McopConstants.MockPlatformSessionId.ToString("D"))
        };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
    }
}

public sealed class HttpActorContextAccessor(IHttpContextAccessor httpContextAccessor)
    : IActorContextAccessor, IActorContextScope
{
    private readonly AsyncLocal<ActorContext?> ambientActor = new();

    public ActorContext Current
    {
        get
        {
            if (ambientActor.Value is { } actor)
            {
                return actor;
            }

            var principal = httpContextAccessor.HttpContext?.User
                ?? throw new InvalidOperationException("No active HTTP actor.");
            var actorId = Guid.Parse(
                principal.FindFirstValue(ClaimTypes.NameIdentifier)
                ?? throw new InvalidOperationException("Actor ID claim missing."));
            return new ActorContext(
                actorId,
                principal.FindFirstValue("mcop_directory_external_id")
                    ?? throw new InvalidOperationException("Directory actor claim missing."),
                principal.FindFirstValue(ClaimTypes.Name) ?? "Onbekende actor",
                principal.FindFirstValue(ClaimTypes.Email) ?? string.Empty,
                principal.FindAll(ClaimTypes.Role).Select(claim => claim.Value).ToArray(),
                Guid.TryParse(
                    principal.FindFirstValue(PlatformAuthenticationDefaults.SessionIdClaim),
                    out var sessionId)
                        ? sessionId
                        : null,
                principal.FindFirstValue("mcop_authentication_method"));
        }
    }

    public IDisposable Push(ActorContext actor)
    {
        var previous = ambientActor.Value;
        ambientActor.Value = actor;
        return new AmbientActorLease(ambientActor, previous);
    }

    private sealed class AmbientActorLease(
        AsyncLocal<ActorContext?> slot,
        ActorContext? previous) : IDisposable
    {
        private bool disposed;

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            slot.Value = previous;
            disposed = true;
        }
    }
}

public sealed class CsrfTokenService
{
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);

    public string GetToken(Guid actorId)
    {
        using var hmac = new HMACSHA256(key);
        return Base64Url(hmac.ComputeHash(Encoding.UTF8.GetBytes(actorId.ToString("D"))));
    }

    public bool Validate(Guid actorId, string supplied)
    {
        var expected = GetToken(actorId);
        return expected.Length == supplied.Length
            && CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(expected),
                Encoding.UTF8.GetBytes(supplied));
    }

    private static string Base64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

public sealed class CsrfMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, CsrfTokenService tokens)
    {
        var unsafeMethod = context.Request.Method is "POST" or "PUT" or "PATCH" or "DELETE";
        if (!unsafeMethod
            || !context.Request.Path.StartsWithSegments("/api/v1")
            || context.User.Identity?.IsAuthenticated != true)
        {
            await next(context);
            return;
        }

        var actorId = Guid.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var supplied = context.Request.Headers["X-CSRF-Token"].ToString();
        if (!tokens.Validate(actorId, supplied))
        {
            throw new McopProblemException(
                403,
                "csrf.invalid",
                "CSRF-controle mislukt",
                "Vernieuw de sessie en probeer opnieuw.");
        }

        await next(context);
    }
}

/// <summary>
/// Marks the very small set of state-changing HTTP operations that are safe for
/// an anonymous demo session. Everything else is denied by default.
/// </summary>
public sealed record DemoMutationClassificationMetadata(bool Allowed, string Reason);

public static class DemoSafeMutationEndpointExtensions
{
    public static RouteHandlerBuilder AllowDemoSafeMutation(
        this RouteHandlerBuilder builder,
        string reason) =>
        builder.WithMetadata(new DemoMutationClassificationMetadata(true, reason));

    public static RouteHandlerBuilder DenyDemoMutation(
        this RouteHandlerBuilder builder,
        string reason) =>
        builder.WithMetadata(new DemoMutationClassificationMetadata(false, reason));
}

public sealed class DemoReadOnlyMiddleware(
    RequestDelegate next,
    ILogger<DemoReadOnlyMiddleware> logger)
{
    private const int DemoUnsafePermitLimit = 10;
    private static readonly TimeSpan DemoUnsafeWindow = TimeSpan.FromMinutes(1);
    private static readonly HashSet<string> UnsafeMethods =
        new(StringComparer.OrdinalIgnoreCase) { "POST", "PUT", "PATCH", "DELETE" };
    private readonly SemaphoreSlim auditPersistenceGate = new(1, 1);
    private readonly PartitionedRateLimiter<string> demoUnsafeLimiter =
        PartitionedRateLimiter.Create<string, string>(partitionKey =>
            RateLimitPartition.GetFixedWindowLimiter(
                partitionKey,
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = DemoUnsafePermitLimit,
                    Window = DemoUnsafeWindow,
                    QueueLimit = 0,
                    AutoReplenishment = true
                }));

    public async Task InvokeAsync(
        HttpContext context,
        McopDbContext database,
        IActorContextAccessor actor,
        IClock clock)
    {
        var authenticationMethod = context.User.FindFirstValue("mcop_authentication_method");
        var isDemo = string.Equals(authenticationMethod, "demo", StringComparison.OrdinalIgnoreCase);
        var isUnsafeApiRequest = UnsafeMethods.Contains(context.Request.Method)
            && context.Request.Path.StartsWithSegments("/api/v1");
        var explicitlySafe = context.GetEndpoint()?.Metadata
            .GetMetadata<DemoMutationClassificationMetadata>()?.Allowed is true;

        if (!isDemo || !isUnsafeApiRequest)
        {
            await next(context);
            return;
        }

        if (explicitlySafe)
        {
            await next(context);
            return;
        }

        var rateLimitIdentity = context.User.FindFirstValue(
            PlatformAuthenticationDefaults.SessionIdClaim)
            ?? context.User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? "unknown";
        var client = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        using var lease = await demoUnsafeLimiter.AcquireAsync(
            $"{rateLimitIdentity}|{client}",
            permitCount: 1,
            context.RequestAborted);
        if (!lease.IsAcquired)
        {
            context.Response.Headers.RetryAfter = ((int)DemoUnsafeWindow.TotalSeconds).ToString();
            throw new McopProblemException(
                StatusCodes.Status429TooManyRequests,
                "rateLimit.exceeded",
                "Te veel verzoeken",
                "De gastdemo begrenst alle muterende API-aanroepen gezamenlijk. Wacht een minuut en probeer opnieuw.");
        }

        logger.LogWarning(
            "Demo mutation denied for {Method} {Path} with correlation {CorrelationId}",
            context.Request.Method,
            context.Request.Path.Value,
            context.GetCorrelationId());
        try
        {
            var actorContext = actor.Current;
            var tenantId = actorContext.PlatformSessionId is { } sessionId
                ? await database.PlatformSessions
                    .Where(item => item.Id == sessionId)
                    .Select(item => item.TenantId)
                    .SingleAsync(context.RequestAborted)
                : throw new InvalidOperationException("Demo session ID ontbreekt voor auditevidence.");
            await auditPersistenceGate.WaitAsync(context.RequestAborted);
            try
            {
                var now = clock.UtcNow;
                var coalescingCutoff = now.Subtract(DemoUnsafeWindow);
                var denialEvidence = database.AuditEvents.AsNoTracking()
                    .Where(item => item.TenantId == tenantId
                        && item.ActorId == actorContext.PlatformUserId
                        && item.EventType == "security.demoMutationDenied");
                var alreadyRecorded = database.Database.ProviderName?.Contains(
                        "Sqlite",
                        StringComparison.OrdinalIgnoreCase) is true
                    ? (await denialEvidence
                            .Select(item => item.OccurredAt)
                            .ToListAsync(context.RequestAborted))
                        .Any(occurredAt => occurredAt >= coalescingCutoff)
                    : await denialEvidence.AnyAsync(
                        item => item.OccurredAt >= coalescingCutoff,
                        context.RequestAborted);
                if (!alreadyRecorded)
                {
                    var payload = JsonSerializer.Serialize(new
                    {
                        method = context.Request.Method,
                        route = context.GetEndpoint()?.DisplayName ?? "unclassified",
                        deniedBy = "DemoReadOnly",
                        coalescingWindowSeconds = (int)DemoUnsafeWindow.TotalSeconds
                    });
                    database.AuditEvents.Add(new AuditEvent
                    {
                        Id = Guid.NewGuid(),
                        TenantId = tenantId,
                        ActorId = actorContext.PlatformUserId,
                        OccurredAt = now,
                        EventType = "security.demoMutationDenied",
                        TargetType = "platform.httpRoute",
                        TargetId = context.GetEndpoint()?.DisplayName,
                        CorrelationId = context.GetCorrelationId(),
                        Classification = "security",
                        Summary = "Een muterende API-aanroep is geweigerd door de centrale demo-read-onlypolicy; herhalingen worden per minuut samengevoegd.",
                        PayloadJson = payload,
                        PayloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant()
                    });
                    await database.SaveChangesAsync(context.RequestAborted);
                }
            }
            finally
            {
                auditPersistenceGate.Release();
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(
                exception,
                "Failed to persist demo mutation denial audit for correlation {CorrelationId}",
                context.GetCorrelationId());
        }
        throw new McopProblemException(
            StatusCodes.Status403Forbidden,
            "demo.readOnly",
            "Demo is alleen-lezen",
            "Deze handeling wijzigt gedeelde platform- of providerstatus en is daarom niet beschikbaar in de demo. Meld u met een geautoriseerd account aan om wijzigingen uit te voeren.");
    }
}

public sealed class WorkerSecretProvider(IConfiguration configuration, IHostEnvironment environment)
{
    private byte[]? cachedSecret;

    public byte[] GetSecret()
    {
        if (cachedSecret is not null)
        {
            return cachedSecret;
        }

        var file = configuration["MCOP_WORKER_SECRET_FILE"];
        if (!string.IsNullOrWhiteSpace(file))
        {
            cachedSecret = Encoding.UTF8.GetBytes(File.ReadAllText(file).Trim());
        }
        else if ((environment.IsDevelopment() || environment.EnvironmentName == "Testing")
            && !string.IsNullOrWhiteSpace(configuration["MCOP_WORKER_SECRET"]))
        {
            cachedSecret = Encoding.UTF8.GetBytes(configuration["MCOP_WORKER_SECRET"]!);
        }
        else
        {
            throw new InvalidOperationException("A worker HMAC secret file is required.");
        }

        if (cachedSecret.Length < 32)
        {
            throw new InvalidOperationException("Worker HMAC secret must contain at least 32 bytes.");
        }

        return cachedSecret;
    }
}

public sealed class WorkerHmacMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(
        HttpContext context,
        WorkerSecretProvider secretProvider,
        IMcopStore store)
    {
        if (!context.Request.Path.StartsWithSegments("/internal/v1"))
        {
            await next(context);
            return;
        }

        var workerId = context.Request.Headers["X-MCOP-Worker-Id"].ToString();
        var timestampText = context.Request.Headers["X-MCOP-Timestamp"].ToString();
        var nonce = context.Request.Headers["X-MCOP-Nonce"].ToString();
        var digestHeader = context.Request.Headers["Digest"].ToString();
        var signature = context.Request.Headers["X-MCOP-Signature"].ToString();
        if (workerId.Length is < 1 or > 128
            || nonce.Length is < 16 or > 128
            || !DateTimeOffset.TryParse(timestampText, out var timestamp)
            || Math.Abs((DateTimeOffset.UtcNow - timestamp).TotalMinutes) > 5)
        {
            throw Unauthorized("worker.authenticationInvalid", "Workerheaders zijn ongeldig of verlopen.");
        }

        context.Request.EnableBuffering();
        using var memory = new MemoryStream();
        await context.Request.Body.CopyToAsync(memory, context.RequestAborted);
        context.Request.Body.Position = 0;
        var bodyBytes = memory.ToArray();
        var bodyDigest = Convert.ToBase64String(SHA256.HashData(bodyBytes));
        var expectedDigest = $"SHA-256={bodyDigest}";
        if (!FixedEquals(expectedDigest, digestHeader))
        {
            throw Unauthorized("worker.digestInvalid", "Requestbodyhash komt niet overeen.");
        }

        var requestTarget = $"{context.Request.PathBase}{context.Request.Path}{context.Request.QueryString}";
        var canonical = string.Join(
            '\n',
            context.Request.Method.ToUpperInvariant(),
            requestTarget,
            timestampText,
            nonce,
            digestHeader);
        using var hmac = new HMACSHA256(secretProvider.GetSecret());
        var expectedSignature = Convert.ToBase64String(
            hmac.ComputeHash(Encoding.UTF8.GetBytes(canonical)));
        if (!FixedEquals(expectedSignature, signature))
        {
            throw Unauthorized("worker.signatureInvalid", "Workersignature is ongeldig.");
        }

        var nonceAccepted = await store.TryUseWorkerNonceAsync(
            workerId,
            nonce,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddMinutes(6),
            context.RequestAborted);
        if (!nonceAccepted)
        {
            throw Unauthorized("worker.replayRejected", "Deze workerrequestnonce is al gebruikt.");
        }

        await next(context);
    }

    private static bool FixedEquals(string expected, string supplied) =>
        expected.Length == supplied.Length
        && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected),
            Encoding.UTF8.GetBytes(supplied));

    private static McopProblemException Unauthorized(string code, string detail) =>
        new(401, code, "Interne workerauthenticatie geweigerd", detail);
}
