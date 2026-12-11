using System.Text.Json;
using System.Threading.RateLimiting;
using System.Reflection;
using System.Runtime.InteropServices;
using Mcop.Api;
using Mcop.Api.Endpoints;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

var builder = WebApplication.CreateBuilder(args);
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    options.SerializerOptions.DictionaryKeyPolicy = JsonNamingPolicy.CamelCase;
});
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<HttpActorContextAccessor>();
builder.Services.AddScoped<IActorContextAccessor>(
    provider => provider.GetRequiredService<HttpActorContextAccessor>());
builder.Services.AddScoped<IActorContextScope>(
    provider => provider.GetRequiredService<HttpActorContextAccessor>());
builder.Services.AddSingleton<CsrfTokenService>();
builder.Services.AddSingleton<WorkerSecretProvider>();
builder.Services.AddScoped<PlatformCookieEvents>();
builder.Services.AddScoped<PlatformSignInService>();
builder.Services.AddScoped<OidcFailureEvents>();
var dataProtection = builder.Services
    .AddDataProtection()
    .SetApplicationName("Microsoft-Cloud-Operations-Platform");
var dataProtectionKeysPath = builder.Configuration["MCOP_DATA_PROTECTION_KEYS_PATH"];
if (!string.IsNullOrWhiteSpace(dataProtectionKeysPath))
{
    Directory.CreateDirectory(dataProtectionKeysPath);
    dataProtection.PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeysPath));
}

var profile = builder.Configuration["MCOP_PROFILE"] ?? "mock";
var oidcTenantId = builder.Configuration["MCOP_PLATFORM_OIDC_TENANT_ID"]?.Trim();
var oidcClientId = builder.Configuration["MCOP_PLATFORM_OIDC_CLIENT_ID"]?.Trim();
var oidcSecretFile = builder.Configuration["MCOP_PLATFORM_OIDC_CLIENT_SECRET_FILE"]?.Trim();
var oidcInitialOperatorEmail = builder.Configuration[
    "MCOP_PLATFORM_OIDC_INITIAL_OPERATOR_EMAIL"]?.Trim();
var oidcInitialOperatorDisplayName = builder.Configuration[
    "MCOP_PLATFORM_OIDC_INITIAL_OPERATOR_DISPLAY_NAME"]?.Trim();
var oidcClientSecret = !string.IsNullOrWhiteSpace(oidcSecretFile) && File.Exists(oidcSecretFile)
    ? File.ReadAllText(oidcSecretFile).Trim()
    : null;
var oidcAnyConfigured = !string.IsNullOrWhiteSpace(oidcTenantId)
    || !string.IsNullOrWhiteSpace(oidcClientId)
    || !string.IsNullOrWhiteSpace(oidcClientSecret);
var oidcConfigured = !string.IsNullOrWhiteSpace(oidcTenantId)
    && !string.IsNullOrWhiteSpace(oidcClientId)
    && !string.IsNullOrWhiteSpace(oidcSecretFile)
    && !string.IsNullOrWhiteSpace(oidcClientSecret);
var publicOrigin = PublicOriginRouting.Parse(builder.Configuration["MCOP_PUBLIC_ORIGIN"]);
var liveProfile = !string.Equals(profile, "mock", StringComparison.OrdinalIgnoreCase);
if (liveProfile
    && (publicOrigin is null
        || !string.Equals(publicOrigin.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
{
    throw new InvalidOperationException(
        "Live profile requires MCOP_PUBLIC_ORIGIN to be one exact absolute HTTPS origin without path, query or fragment.");
}
if (oidcAnyConfigured && !oidcConfigured)
{
    throw new InvalidOperationException(
        "Platform OIDC requires tenant ID, client ID and a readable client-secret file.");
}
if (oidcConfigured && publicOrigin is null)
{
    throw new InvalidOperationException(
        "Platform OIDC requires MCOP_PUBLIC_ORIGIN to be one exact absolute HTTP(S) origin without path, query or fragment.");
}
var oidcInitialOperatorAnyConfigured =
    !string.IsNullOrWhiteSpace(oidcInitialOperatorEmail)
    || !string.IsNullOrWhiteSpace(oidcInitialOperatorDisplayName);
if (oidcInitialOperatorAnyConfigured
    && (!oidcConfigured
        || string.IsNullOrWhiteSpace(oidcInitialOperatorEmail)
        || string.IsNullOrWhiteSpace(oidcInitialOperatorDisplayName)))
{
    throw new InvalidOperationException(
        "Initial platform OIDC operator provisioning requires configured OIDC plus both operator email and display name.");
}

var authentication = builder.Services
    .AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = PlatformAuthenticationDefaults.SmartScheme;
        options.DefaultChallengeScheme = PlatformAuthenticationDefaults.SmartScheme;
        options.DefaultSignInScheme = PlatformAuthenticationDefaults.CookieScheme;
        options.DefaultSignOutScheme = PlatformAuthenticationDefaults.CookieScheme;
    })
    .AddPolicyScheme(
        PlatformAuthenticationDefaults.SmartScheme,
        PlatformAuthenticationDefaults.SmartScheme,
        options =>
        {
            options.ForwardDefaultSelector = context =>
            {
                if (context.Request.Cookies.ContainsKey("__Host-mcop-session")
                    || context.Request.Cookies.ContainsKey("mcop-session"))
                {
                    return PlatformAuthenticationDefaults.CookieScheme;
                }

                var runtimeConfiguration = context.RequestServices
                    .GetRequiredService<IConfiguration>();
                var runtimeMockAuth = string.Equals(
                        runtimeConfiguration["MCOP_PROFILE"],
                        "mock",
                        StringComparison.OrdinalIgnoreCase)
                    && bool.TryParse(
                        runtimeConfiguration["MCOP_ALLOW_MOCK_AUTH"],
                        out var runtimeAllowMock)
                    && runtimeAllowMock;
                var runtimeAutoBootstrap = !bool.TryParse(
                        runtimeConfiguration["MCOP_AUTO_BOOTSTRAP_MOCK"],
                        out var runtimeConfiguredAutoBootstrap)
                    || runtimeConfiguredAutoBootstrap;
                return runtimeMockAuth && runtimeAutoBootstrap
                    ? MockAuthenticationHandler.SchemeName
                    : PlatformAuthenticationDefaults.CookieScheme;
            };
        })
    .AddCookie(
        PlatformAuthenticationDefaults.CookieScheme,
        options =>
        {
            options.Cookie.Name = string.Equals(profile, "mock", StringComparison.OrdinalIgnoreCase)
                ? "mcop-session"
                : "__Host-mcop-session";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.SecurePolicy = string.Equals(profile, "mock", StringComparison.OrdinalIgnoreCase)
                ? CookieSecurePolicy.SameAsRequest
                : CookieSecurePolicy.Always;
            options.Cookie.Path = "/";
            options.ExpireTimeSpan = TimeSpan.FromMinutes(30);
            options.SlidingExpiration = false;
            options.EventsType = typeof(PlatformCookieEvents);
        })
    .AddScheme<AuthenticationSchemeOptions, MockAuthenticationHandler>(
        MockAuthenticationHandler.SchemeName,
        _ => { });
builder.Services
    .AddOptions<CookieAuthenticationOptions>(
        PlatformAuthenticationDefaults.CookieScheme)
    .Configure<IConfiguration>((options, runtimeConfiguration) =>
    {
        var runtimeMockProfile = string.Equals(
            runtimeConfiguration["MCOP_PROFILE"],
            "mock",
            StringComparison.OrdinalIgnoreCase);
        options.Cookie.Name = runtimeMockProfile
            ? "mcop-session"
            : "__Host-mcop-session";
        options.Cookie.SecurePolicy = runtimeMockProfile
            ? CookieSecurePolicy.SameAsRequest
            : CookieSecurePolicy.Always;
    });
if (oidcConfigured)
{
    authentication.AddOpenIdConnect(
        PlatformAuthenticationDefaults.OidcScheme,
        options =>
        {
            options.SignInScheme = PlatformAuthenticationDefaults.CookieScheme;
            options.Authority = $"https://login.microsoftonline.com/{oidcTenantId}/v2.0";
            options.ClientId = oidcClientId!;
            options.ClientSecret = oidcClientSecret!;
            options.ResponseType = OpenIdConnectResponseType.Code;
            options.UsePkce = true;
            options.SaveTokens = false;
            options.MapInboundClaims = false;
            options.GetClaimsFromUserInfoEndpoint = false;
            options.RequireHttpsMetadata = true;
            options.CallbackPath = "/signin-oidc";
            options.SignedOutCallbackPath = "/signout-callback-oidc";
            options.Scope.Clear();
            options.Scope.Add("openid");
            options.Scope.Add("profile");
            options.Scope.Add("email");
            options.TokenValidationParameters.NameClaimType = "name";
            options.TokenValidationParameters.RoleClaimType = "mcop_never_trust_external_role";
            options.Events.OnRedirectToIdentityProvider = context =>
            {
                context.ProtocolMessage.RedirectUri = PublicOriginRouting.BuildPath(
                    publicOrigin!,
                    "/signin-oidc");
                return Task.CompletedTask;
            };
            options.Events.OnTokenValidated = async context =>
            {
                var service = context.HttpContext.RequestServices
                    .GetRequiredService<PlatformSignInService>();
                await service.CompleteOidcLoginAsync(
                    context,
                    context.HttpContext.RequestAborted);
            };
            options.Events.OnRemoteFailure = context =>
                context.HttpContext.RequestServices
                    .GetRequiredService<OidcFailureEvents>()
                    .HandleRemoteFailureAsync(context);
        });
}
builder.Services.AddAuthorization();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.ContentType = "application/problem+json";
        context.HttpContext.Response.Headers["Retry-After"] = "60";
        await context.HttpContext.Response.WriteAsJsonAsync(
            new
            {
                type = "https://mcop.example/problems/rateLimit.exceeded",
                title = "Te veel verzoeken",
                status = 429,
                code = "rateLimit.exceeded",
                detail = "Wacht tot het rate-limitvenster is vernieuwd en probeer daarna opnieuw.",
                correlationId = context.HttpContext.GetCorrelationId()
            },
            cancellationToken);
    };
    options.AddPolicy(
        "authentication",
        context => RateLimitPartition.GetFixedWindowLimiter(
            RateLimitPartitionKey(context, "authentication"),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(15),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.AddPolicy(
        "search",
        context => RateLimitPartition.GetFixedWindowLimiter(
            RateLimitPartitionKey(context, "search"),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 120,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.AddPolicy(
        "write",
        context => RateLimitPartition.GetFixedWindowLimiter(
            RateLimitPartitionKey(context, "write"),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 40,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
});
builder.Services.AddMcopInfrastructure(builder.Configuration, builder.Environment);
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor
        | ForwardedHeaders.XForwardedProto
        | ForwardedHeaders.XForwardedHost;
    options.ForwardLimit = 1;
    var trustedProxies = builder.Configuration["MCOP_TRUSTED_PROXY_IPS"];
    if (!string.IsNullOrWhiteSpace(trustedProxies))
    {
        foreach (var value in trustedProxies.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!System.Net.IPAddress.TryParse(value, out var address))
            {
                throw new InvalidOperationException($"Invalid trusted proxy IP '{value}'.");
            }

            options.KnownProxies.Add(address);
        }
    }
});

var app = builder.Build();
if (!string.IsNullOrWhiteSpace(dataProtectionKeysPath))
{
    _ = app.Services
        .GetRequiredService<IDataProtectionProvider>()
        .CreateProtector("MCOP.PlatformSession.KeyringReadiness.v1")
        .Protect("keyring-readiness");
}
app.UseForwardedHeaders();
app.UseMiddleware<ForwardedClientDiagnosticsMiddleware>();
app.UseMiddleware<ProblemResponseMiddleware>();
app.UseMiddleware<CorrelationMiddleware>();
app.UseMiddleware<SecurityHeadersMiddleware>();
app.UseMiddleware<PublicOriginSecurityMiddleware>();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<CsrfMiddleware>();
app.UseMiddleware<DemoReadOnlyMiddleware>();
app.UseMiddleware<WorkerHmacMiddleware>();

app.MapGet("/health/live", () => Results.Ok(new { status = "healthy" })).AllowAnonymous();
app.MapGet(
    "/health/ready",
    async (PlatformReadinessService readiness, CancellationToken cancellationToken) =>
    {
        var snapshot = await readiness.CheckAsync(cancellationToken);
        var response = new
        {
            status = snapshot.Ready ? "ready" : "unready",
            snapshot.Database,
            snapshot.Migrations,
            snapshot.Keyring,
            snapshot.AuditWrite,
            snapshot.HostedLoops,
            snapshot.ExternalWorker,
            providerHealth = "functional-degradation-only",
            snapshot.CheckedAt,
            snapshot.UnhealthyComponents
        };
        return snapshot.Ready
            ? Results.Ok(response)
            : Results.Json(response, statusCode: StatusCodes.Status503ServiceUnavailable);
    })
    .AllowAnonymous();

app.MapGet(
        "/api/v1/setup/status",
        (PlatformSetupService service, CancellationToken cancellationToken) =>
            service.GetStatusAsync(cancellationToken))
    .AllowAnonymous();
app.MapPost(
        "/api/v1/setup/bootstrap-admin",
        async (
            BootstrapAdminRequestDto request,
            HttpContext httpContext,
            PlatformSetupService setup,
            PlatformSignInService signIn,
            CsrfTokenService csrf,
            CancellationToken cancellationToken) =>
        {
            var result = await setup.BootstrapAdminAsync(
                request,
                httpContext.Request.Headers["X-MCOP-Bootstrap-Token"].ToString(),
                httpContext.GetCorrelationId(),
                cancellationToken);
            var user = new Mcop.Domain.PlatformUser
            {
                Id = result.ActorId,
                TenantId = result.TenantId,
                DisplayName = result.Session.Actor.DisplayName,
                Email = result.Session.Actor.Email,
                DirectoryExternalId = string.Equals(profile, "mock", StringComparison.OrdinalIgnoreCase)
                    ? Mcop.Domain.McopConstants.MockActorDirectoryExternalId
                    : $"local-bootstrap:{result.ActorId:D}",
                RolesJson = JsonSerializer.Serialize(result.Session.Roles)
            };
            var principal = await signIn.CreateLocalPrincipalAsync(
                user,
                "bootstrap-recovery",
                cancellationToken);
            await httpContext.SignInAsync(
                PlatformAuthenticationDefaults.CookieScheme,
                principal,
                new AuthenticationProperties
                {
                    IsPersistent = false,
                    AllowRefresh = false,
                    ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(30)
                });
            httpContext.Response.Headers["X-CSRF-Token"] = csrf.GetToken(result.ActorId);
            return Results.Created("/api/v1/setup/status", result.Session);
        })
    .RequireRateLimiting("authentication")
    .DenyDemoMutation("Bootstrap wijzigt platformidentiteit en installatiestatus en is nooit beschikbaar voor een bestaande demosessie.")
    .AllowAnonymous();
app.MapGet(
        "/api/v1/auth/login",
        (string? returnUrl) =>
        {
            if (!oidcConfigured)
            {
                throw new McopProblemException(
                    503,
                    "auth.oidcNotConfigured",
                    "OIDC niet geconfigureerd",
                    "Configureer platform-OIDC via gemounte secrets; gebruik lokale recovery alleen voor bootstrap of herstel.");
            }

            var safeReturnUrl = NormalizeLocalReturnUrl(returnUrl, "/");
            return Results.Challenge(
                new AuthenticationProperties { RedirectUri = safeReturnUrl },
                [PlatformAuthenticationDefaults.OidcScheme]);
        })
    .RequireRateLimiting("authentication")
    .AllowAnonymous();
app.MapPost(
        "/api/v1/auth/recovery/login",
        async (
            RecoveryLoginRequestDto request,
            HttpContext httpContext,
            PlatformSetupService setup,
            PlatformSignInService signIn,
            CancellationToken cancellationToken) =>
        {
            var user = await setup.ValidateLocalCredentialAsync(request, cancellationToken);
            if (user is null)
            {
                throw new McopProblemException(
                    401,
                    "auth.credentialsInvalid",
                    "Aanmelding geweigerd",
                    "De lokale recoverygegevens zijn ongeldig of tijdelijk vergrendeld.");
            }

            var principal = await signIn.CreateLocalPrincipalAsync(
                user,
                "local-recovery",
                cancellationToken);
            await httpContext.SignInAsync(
                PlatformAuthenticationDefaults.CookieScheme,
                principal,
                new AuthenticationProperties
                {
                    IsPersistent = false,
                    AllowRefresh = false,
                    ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(30)
                });
            return Results.NoContent();
        })
    .RequireRateLimiting("authentication")
    .DenyDemoMutation("Recoverylogin mag een bestaande demo-identiteit niet naar een krachtigere lokale identiteit laten overschakelen.")
    .AllowAnonymous();
app.MapPost(
        "/api/v1/auth/demo/login",
        async (
            HttpContext httpContext,
            McopDbContext database,
            IConfiguration configuration,
            PlatformSignInService signIn,
            CancellationToken cancellationToken) =>
        {
            if (!PlatformSetupService.DemoAvailable(configuration))
            {
                throw new McopProblemException(
                    404,
                    "demo.unavailable",
                    "Demo niet beschikbaar",
                    "Deze omgeving heeft de gesimuleerde demo-modus niet ingeschakeld.");
            }

            var demoActor = await database.PlatformUsers.SingleAsync(
                item => item.Id == Mcop.Domain.McopConstants.MockActorId,
                cancellationToken);
            var principal = await signIn.CreateLocalPrincipalAsync(
                demoActor,
                "demo",
                cancellationToken);
            await httpContext.SignInAsync(
                PlatformAuthenticationDefaults.CookieScheme,
                principal,
                new AuthenticationProperties
                {
                    IsPersistent = false,
                    AllowRefresh = false,
                    ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(30)
                });
            return Results.NoContent();
        })
    .RequireRateLimiting("authentication")
    .AllowDemoSafeMutation("Maakt uitsluitend een nieuwe, begrensde alleen-lezen demosessie aan.")
    .AllowAnonymous();

var publicApi = app.MapGroup("/api/v1")
    .WithMetadata(new DemoMutationClassificationMetadata(
        false,
        "Alle muterende publieke API-routes zijn standaard verboden voor demo-identiteiten."))
    .RequireAuthorization();
publicApi.MapPlatformEndpoints();
publicApi.MapTenancyEndpoints();
publicApi.MapProviderEndpoints();
publicApi.MapIdentityEndpoints();
publicApi.MapActionEndpoints();
publicApi.MapLicensingEndpoints();
publicApi.MapCollaborationEndpoints();
publicApi.MapDeviceEndpoints();
publicApi.MapAzureEndpoints();
publicApi.MapWorkflowEndpoints();
publicApi.MapGovernanceEndpoints();
publicApi.MapSecurityEndpoints();
publicApi.MapConfigurationEndpoints();
publicApi.MapIntelligenceEndpoints();
publicApi.MapOperationsEndpoints();
var internalApi = app.MapGroup("/internal/v1");
internalApi.MapPost(
    "/workers/register",
    (
        WorkerRegistrationRequest request,
        WorkerControlService service,
        CancellationToken cancellationToken) =>
        service.RegisterAsync(request, cancellationToken));
internalApi.MapPost(
    "/workers/{workerId}/heartbeat",
    async (
        string workerId,
        WorkerHeartbeatRequest request,
        WorkerControlService service,
        CancellationToken cancellationToken) =>
    {
        await service.HeartbeatWorkerAsync(workerId, request, cancellationToken);
        return Results.NoContent();
    });
internalApi.MapPost(
    "/jobs/claim",
    async (
        JobClaimRequest request,
        WorkerControlService service,
        CancellationToken cancellationToken) =>
    {
        var claim = await service.ClaimAsync(request, cancellationToken);
        return claim is null ? Results.NoContent() : Results.Ok(claim);
    });
internalApi.MapPost(
    "/jobs/{jobId:guid}/heartbeat",
    async (
        Guid jobId,
        JobHeartbeatRequest request,
        WorkerControlService service,
        CancellationToken cancellationToken) =>
    {
        await service.HeartbeatJobAsync(jobId, request, cancellationToken);
        return Results.NoContent();
    });
internalApi.MapPost(
    "/jobs/{jobId:guid}/events",
    async (
        Guid jobId,
        WorkerEventRequest request,
        WorkerControlService service,
        CancellationToken cancellationToken) =>
    {
        await service.AppendEventAsync(jobId, request, cancellationToken);
        return Results.Accepted();
    });
internalApi.MapGet(
    "/jobs/{jobId:guid}/cancellation",
    (
        Guid jobId,
        string leaseId,
        string executionGrant,
        WorkerControlService service,
        CancellationToken cancellationToken) =>
        service.GetCancellationAsync(jobId, leaseId, executionGrant, cancellationToken));
internalApi.MapPost(
    "/jobs/{jobId:guid}/complete",
    async (
        Guid jobId,
        JobCompletionRequest request,
        WorkerControlService service,
        CancellationToken cancellationToken) =>
    {
        await service.CompleteAsync(jobId, request, cancellationToken);
        return Results.NoContent();
    });
internalApi.MapPost(
    "/jobs/{jobId:guid}/fail",
    async (
        Guid jobId,
        JobFailureRequest request,
        WorkerControlService service,
        CancellationToken cancellationToken) =>
    {
        await service.FailAsync(jobId, request, cancellationToken);
        return Results.NoContent();
    });

await app.Services.InitializeMcopDatabaseAsync(profile);
if (bool.TryParse(app.Configuration["MCOP_MIGRATION_ONLY"], out var migrationOnly)
    && migrationOnly)
{
    return;
}
await app.RunAsync();

static string RateLimitPartitionKey(HttpContext context, string policy)
{
    var client = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    var routeTemplate = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText
        ?? "unmatched";
    return $"{policy}|{client}|{routeTemplate}";
}

static string NormalizeLocalReturnUrl(string? value, string fallback)
{
    if (string.IsNullOrWhiteSpace(value)
        || !value.StartsWith("/", StringComparison.Ordinal)
        || value.StartsWith("//", StringComparison.Ordinal)
        || value.Contains('\\'))
    {
        return fallback;
    }

    return value;
}

public partial class Program;
