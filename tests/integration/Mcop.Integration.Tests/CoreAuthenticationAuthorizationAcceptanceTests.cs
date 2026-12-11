using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mcop.Integration.Tests;

public sealed class CoreAuthenticationAuthorizationAcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData("grant-revoked")]
    [InlineData("grant-expired")]
    [InlineData("tenant-disabled")]
    [InlineData("roles-changed")]
    public async Task CookieSession_FailsClosedWhenAuthorizationContextChanges(string change)
    {
        using var factory = DemoFactory();
        using var client = factory.CreateClient(
            new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://localhost")
            });

        using (var login = await client.PostAsync("/api/v1/auth/demo/login", null))
        {
            Assert.Equal(HttpStatusCode.NoContent, login.StatusCode);
        }

        using (var active = await client.GetAsync("/api/v1/session"))
        {
            active.EnsureSuccessStatusCode();
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            switch (change)
            {
                case "grant-revoked":
                {
                    var grant = await CurrentGrantAsync(database);
                    grant.Status = "revoked";
                    grant.UpdatedAt = DateTimeOffset.UtcNow;
                    break;
                }
                case "grant-expired":
                {
                    var grant = await CurrentGrantAsync(database);
                    grant.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
                    grant.UpdatedAt = DateTimeOffset.UtcNow;
                    break;
                }
                case "tenant-disabled":
                {
                    var tenant = await database.Tenants.SingleAsync(
                        item => item.Id == McopConstants.MockTenantId);
                    tenant.Status = "disabled";
                    break;
                }
                case "roles-changed":
                {
                    var actor = await database.PlatformUsers.SingleAsync(
                        item => item.Id == McopConstants.MockActorId);
                    actor.RolesJson = JsonSerializer.Serialize(
                        new[] { McopConstants.AuditorRole },
                        JsonOptions);
                    break;
                }
                default:
                    throw new InvalidOperationException($"Unknown session change '{change}'.");
            }

            await database.SaveChangesAsync();
        }

        using var rejected = await client.GetAsync("/api/v1/session");
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
    }

    [Fact]
    public async Task ExpiredCapability_IsExcludedFromSessionAndDirectCapabilityLookup()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();

        using (var initial = await client.GetAsync("/api/v1/session"))
        {
            initial.EnsureSuccessStatusCode();
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var capability = await database.Capabilities.SingleAsync(
                item => item.TenantId == McopConstants.MockTenantId
                    && item.ActorId == McopConstants.MockActorId
                    && item.Code == "user.read");
            capability.ValidUntil = DateTimeOffset.UtcNow.AddMinutes(-1);
            await database.SaveChangesAsync();

            var store = scope.ServiceProvider.GetRequiredService<IMcopStore>();
            Assert.Null(await store.GetCapabilityAsync(
                McopConstants.MockTenantId,
                McopConstants.MockActorId,
                "user.read",
                CancellationToken.None));
        }

        using (var refreshed = await client.GetAsync("/api/v1/session"))
        {
            refreshed.EnsureSuccessStatusCode();
            var session = await refreshed.Content.ReadFromJsonAsync<SessionContextDto>(JsonOptions);
            Assert.NotNull(session);
            Assert.DoesNotContain(session.Capabilities, item => item.Code == "user.read");
        }
    }

    [Fact]
    public async Task DirectoryObjectIdentity_IsUniqueWithinTenant()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();

        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var existing = await database.PlatformUsers.AsNoTracking().SingleAsync(
            item => item.Id == McopConstants.MockActorId);
        database.PlatformUsers.Add(new PlatformUser
        {
            Id = Guid.NewGuid(),
            TenantId = existing.TenantId,
            DisplayName = "Duplicate directory identity",
            Email = $"duplicate-{Guid.NewGuid():N}@example.test",
            DirectoryExternalId = existing.DirectoryExternalId,
            RolesJson = JsonSerializer.Serialize(
                new[] { McopConstants.AuditorRole },
                JsonOptions)
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => database.SaveChangesAsync());
    }

    [Fact]
    public async Task RecoveryCredential_FiveConcurrentFailuresLockAtomicallyAndRejectCorrectPasswordUntilExpiry()
    {
        const string email = "soft-lock-recovery@example.test";
        const string password = "Recovery-Soft-Lock!2026";
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();

        Guid credentialId;
        await using (var seedScope = factory.Services.CreateAsyncScope())
        {
            var database = seedScope.ServiceProvider.GetRequiredService<McopDbContext>();
            var credential = new LocalPlatformCredential
            {
                Id = Guid.NewGuid(),
                ActorId = McopConstants.MockActorId,
                NormalizedEmail = email.ToUpperInvariant(),
                PasswordHash = PlatformPasswordHasher.Hash(password),
                FailedAttempts = 0,
                RecoveryOnly = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            credentialId = credential.Id;
            database.LocalPlatformCredentials.Add(credential);
            await database.SaveChangesAsync();
        }

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attemptsReady = 0;
        var attempts = Enumerable.Range(0, 5).Select(async _ =>
        {
            await using var attemptScope = factory.Services.CreateAsyncScope();
            var service = attemptScope.ServiceProvider.GetRequiredService<PlatformSetupService>();
            if (Interlocked.Increment(ref attemptsReady) == 5)
            {
                ready.SetResult();
            }

            await ready.Task;
            return await service.ValidateLocalCredentialAsync(
                new RecoveryLoginRequestDto(email, "Incorrect-Recovery!2026"),
                CancellationToken.None);
        });
        Assert.All(await Task.WhenAll(attempts), Assert.Null);

        DateTimeOffset originalLock;
        await using (var lockedScope = factory.Services.CreateAsyncScope())
        {
            var database = lockedScope.ServiceProvider.GetRequiredService<McopDbContext>();
            var credential = await database.LocalPlatformCredentials
                .AsNoTracking()
                .SingleAsync(item => item.Id == credentialId);
            Assert.NotNull(credential.LockedUntil);
            originalLock = credential.LockedUntil.Value;
            Assert.Equal(0, credential.FailedAttempts);
            Assert.Null(credential.LastUsedAt);
        }

        await using (var activeLockScope = factory.Services.CreateAsyncScope())
        {
            var service = activeLockScope.ServiceProvider.GetRequiredService<PlatformSetupService>();
            Assert.Null(await service.ValidateLocalCredentialAsync(
                new RecoveryLoginRequestDto(email, "Still-Incorrect-Recovery!2026"),
                CancellationToken.None));
            Assert.Null(await service.ValidateLocalCredentialAsync(
                new RecoveryLoginRequestDto(email, password),
                CancellationToken.None));
        }

        await using (var unchangedScope = factory.Services.CreateAsyncScope())
        {
            var database = unchangedScope.ServiceProvider.GetRequiredService<McopDbContext>();
            var credential = await database.LocalPlatformCredentials
                .SingleAsync(item => item.Id == credentialId);
            Assert.Equal(originalLock, credential.LockedUntil);
            Assert.Equal(0, credential.FailedAttempts);
            Assert.Null(credential.LastUsedAt);
            credential.LockedUntil = DateTimeOffset.UtcNow.AddSeconds(-1);
            await database.SaveChangesAsync();
        }

        await using (var expiredLockScope = factory.Services.CreateAsyncScope())
        {
            var service = expiredLockScope.ServiceProvider.GetRequiredService<PlatformSetupService>();
            var actor = await service.ValidateLocalCredentialAsync(
                new RecoveryLoginRequestDto(email, password),
                CancellationToken.None);
            Assert.NotNull(actor);
            Assert.Equal(McopConstants.MockActorId, actor.Id);
        }

        await using (var authenticatedScope = factory.Services.CreateAsyncScope())
        {
            var database = authenticatedScope.ServiceProvider.GetRequiredService<McopDbContext>();
            var credential = await database.LocalPlatformCredentials
                .AsNoTracking()
                .SingleAsync(item => item.Id == credentialId);
            Assert.Null(credential.LockedUntil);
            Assert.Equal(0, credential.FailedAttempts);
            Assert.NotNull(credential.LastUsedAt);
        }
    }

    private static McopWebApplicationFactory DemoFactory() =>
        new(
            "healthy",
            autoBootstrapMock: false,
            profile: "live",
            configurationOverrides: new Dictionary<string, string?>
            {
                ["MCOP_ENABLE_DEMO"] = "true"
            });

    private static Task<TenantAccessGrant> CurrentGrantAsync(McopDbContext database) =>
        database.TenantAccessGrants.SingleAsync(
            item => item.ActorId == McopConstants.MockActorId
                && item.TenantId == McopConstants.MockTenantId);
}
