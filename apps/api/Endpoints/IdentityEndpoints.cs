using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Api.Endpoints;

/// <summary>Zoeken, gebruikers, groepen, objectdetails en identityrelaties.</summary>
internal static class IdentityEndpoints
{
    public static void MapIdentityEndpoints(this RouteGroupBuilder publicApi)
    {
        publicApi.MapGet(
            "/search",
            (
                string q,
                int? pageSize,
                M1PlatformService service,
                CancellationToken cancellationToken) =>
                service.SearchAsync(q, pageSize ?? 50, cancellationToken))
            .RequireRateLimiting("search");

        publicApi.MapGet(
            "/users",
            (
                string? q,
                string? status,
                string? sourceOfAuthority,
                string? sort,
                string? cursor,
                int? pageSize,
                M3IdentityService service,
                CancellationToken cancellationToken) =>
                service.ListUsersAsync(q, status, sourceOfAuthority, sort, cursor, pageSize ?? 50, cancellationToken))
            .RequireRateLimiting("search");

        publicApi.MapGet(
            "/groups",
            (
                string? q,
                string? status,
                string? sourceOfAuthority,
                string? groupKind,
                string? sort,
                string? cursor,
                int? pageSize,
                M3IdentityService service,
                CancellationToken cancellationToken) =>
                service.ListGroupsAsync(q, status, sourceOfAuthority, groupKind, sort, cursor, pageSize ?? 50, cancellationToken))
            .RequireRateLimiting("search");

        publicApi.MapGet(
            "/objects/{id:guid}",
            (
                Guid id,
                M1PlatformService service,
                CancellationToken cancellationToken) =>
                service.GetObjectAsync(id, cancellationToken));

        publicApi.MapPost(
                "/objects/{id:guid}/refresh",
                (
                    Guid id,
                    M3IdentityService service,
                    CancellationToken cancellationToken) =>
                    service.RefreshObjectAsync(id, cancellationToken))
            .RequireRateLimiting("write")
            .DenyDemoMutation("Een live refresh bevraagt een echte provider en hoort niet bij een gesimuleerde demo.");

        publicApi.MapGet(
            "/objects/{id:guid}/relationships",
            (
                Guid id,
                M1PlatformService service,
                CancellationToken cancellationToken) =>
                service.ListObjectRelationshipsAsync(id, cancellationToken));

        publicApi.MapGet(
            "/identity/objects/{id:guid}",
            (
                Guid id,
                M3IdentityService service,
                CancellationToken cancellationToken) =>
                service.GetIdentityObjectAsync(id, cancellationToken));
    }
}
