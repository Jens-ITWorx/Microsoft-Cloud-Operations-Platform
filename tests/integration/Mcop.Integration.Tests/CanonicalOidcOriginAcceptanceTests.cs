using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Mcop.Api;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Mcop.Integration.Tests;

public sealed class CanonicalOidcOriginAcceptanceTests
{
    private const string PrimaryOrigin = "https://primary.example";
    private const string AliasHost = "alias.example";

    [Fact]
    public async Task AliasLogin_CanonicalizesBeforeChallenge_AndPrimaryUsesExactRedirectUri()
    {
        var secretFile = Path.Combine(
            Path.GetTempPath(),
            $"mcop-platform-oidc-{Guid.NewGuid():N}");
        await File.WriteAllTextAsync(
            secretFile,
            "integration-only-platform-oidc-secret-0000000001");

        try
        {
            Assert.True(File.Exists(secretFile));
            using var factory = new OidcTestFactory(secretFile);
            Assert.Equal(
                secretFile,
                factory.Services.GetRequiredService<IConfiguration>()[
                    "MCOP_PLATFORM_OIDC_CLIENT_SECRET_FILE"]);
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                BaseAddress = new Uri("http://localhost")
            });

            await AssertCanonicalLoginAsync(client, AliasHost, "https");
            await AssertCanonicalLoginAsync(client, new Uri(PrimaryOrigin).Host, "http");
            await AssertAliasApiRejectedAsync(client, HttpMethod.Get, "/api/v1/setup/status");
            await AssertAliasApiRejectedAsync(client, HttpMethod.Post, "/api/v1/auth/demo/login");

            using var primaryRequest = new HttpRequestMessage(
                HttpMethod.Get,
                "/api/v1/auth/login?returnUrl=%2Fsettings%2Fproviders");
            AddForwardedOrigin(primaryRequest, new Uri(PrimaryOrigin).Host, "https");
            using var primaryResponse = await client.SendAsync(primaryRequest);

            var primaryBody = await primaryResponse.Content.ReadAsStringAsync();
            Assert.True(
                primaryResponse.StatusCode == HttpStatusCode.Redirect,
                $"Expected OIDC challenge redirect, received {(int)primaryResponse.StatusCode}: {primaryBody}");
            var authorizationUri = Assert.IsType<Uri>(primaryResponse.Headers.Location);
            Assert.Equal("identity.example.test", authorizationUri.Host);
            var authorizationQuery = QueryHelpers.ParseQuery(authorizationUri.Query);
            Assert.Equal(
                $"{PrimaryOrigin}/signin-oidc",
                authorizationQuery[OpenIdConnectParameterNames.RedirectUri].ToString());
            Assert.DoesNotContain(AliasHost, authorizationUri.ToString(), StringComparison.OrdinalIgnoreCase);

            var cookies = Assert.IsAssignableFrom<IEnumerable<string>>(
                primaryResponse.Headers.GetValues("Set-Cookie")).ToArray();
            Assert.Contains(
                cookies,
                value => value.Contains("Correlation", StringComparison.OrdinalIgnoreCase));
            Assert.All(
                cookies,
                value => Assert.DoesNotContain("Domain=", value, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            File.Delete(secretFile);
        }
    }

    private static async Task AssertAliasApiRejectedAsync(
        HttpClient client,
        HttpMethod method,
        string path)
    {
        using var request = new HttpRequestMessage(method, path);
        AddForwardedOrigin(request, AliasHost, "https");
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("request.originRejected", problem.GetProperty("code").GetString());
        Assert.False(response.Headers.TryGetValues("Set-Cookie", out _));
    }

    private static async Task AssertCanonicalLoginAsync(
        HttpClient client,
        string host,
        string scheme)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/api/v1/auth/login?returnUrl=%2Fsettings%2Fproviders");
        AddForwardedOrigin(request, host, scheme);
        using var response = await client.SendAsync(request);

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == HttpStatusCode.PermanentRedirect,
            $"Expected canonical 308, received {(int)response.StatusCode}: {body}");
        Assert.Equal(
            new Uri($"{PrimaryOrigin}/api/v1/auth/login?returnUrl=%2Fsettings%2Fproviders"),
            response.Headers.Location);
        Assert.False(response.Headers.TryGetValues("Set-Cookie", out _));
    }

    private static void AddForwardedOrigin(
        HttpRequestMessage request,
        string host,
        string scheme)
    {
        request.Headers.TryAddWithoutValidation("X-Forwarded-Host", host);
        request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", scheme);
    }

    private sealed class OidcTestFactory(string secretFile) : McopWebApplicationFactory(
        "healthy",
        autoBootstrapMock: false,
        profile: "live",
        configurationOverrides: new Dictionary<string, string?>
        {
            ["MCOP_PUBLIC_ORIGIN"] = PrimaryOrigin,
            ["MCOP_ALLOWED_HOSTS"] = $"primary.example,{AliasHost}",
            ["MCOP_PLATFORM_OIDC_TENANT_ID"] = "11111111-2222-3333-4444-555555555555",
            ["MCOP_PLATFORM_OIDC_CLIENT_ID"] = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
            ["MCOP_PLATFORM_OIDC_CLIENT_SECRET_FILE"] = secretFile
        })
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("MCOP_PUBLIC_ORIGIN", PrimaryOrigin);
            builder.UseSetting(
                "MCOP_PLATFORM_OIDC_TENANT_ID",
                "11111111-2222-3333-4444-555555555555");
            builder.UseSetting(
                "MCOP_PLATFORM_OIDC_CLIENT_ID",
                "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
            builder.UseSetting("MCOP_PLATFORM_OIDC_CLIENT_SECRET_FILE", secretFile);
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
                services.PostConfigure<OpenIdConnectOptions>(
                    PlatformAuthenticationDefaults.OidcScheme,
                    options =>
                    {
                        var configuration = new OpenIdConnectConfiguration
                        {
                            AuthorizationEndpoint = "https://identity.example.test/oauth2/v2.0/authorize",
                            TokenEndpoint = "https://identity.example.test/oauth2/v2.0/token",
                            Issuer = "https://identity.example.test/v2.0"
                        };
                        options.Configuration = configuration;
                        options.ConfigurationManager =
                            new StaticConfigurationManager<OpenIdConnectConfiguration>(
                                configuration);
                    }));
        }
    }
}
