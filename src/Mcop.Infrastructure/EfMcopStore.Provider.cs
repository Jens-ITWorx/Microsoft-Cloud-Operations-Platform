using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Mcop.Infrastructure;

/// <summary>Providerverbindingen, sessies, capabilities en tenantgrants.</summary>
public sealed partial class EfMcopStore
{
    public async Task<IReadOnlyList<string>> GetTenantActionScopesAsync(
        Guid tenantId,
        Guid actorId,
        CancellationToken cancellationToken)
    {
        var grant = await context.TenantAccessGrants
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.TenantId == tenantId
                    && item.ActorId == actorId
                    && item.Status == "active",
                cancellationToken);
        if (grant is null
            || grant.CustomerApprovedAt is null
            || grant.ExpiresAt is { } expiresAt && expiresAt <= DateTimeOffset.UtcNow)
        {
            return [];
        }

        return DeserializeStringArray(grant.ActionScopesJson);
    }

    public async Task<IReadOnlyList<ProviderConnection>> ListProviderConnectionsAsync(
        Guid tenantId,
        CancellationToken cancellationToken) =>
        await context.ProviderConnections
            .AsNoTracking()
            .Where(item => item.TenantId == tenantId)
            .OrderBy(item => item.ProviderCode)
            .ToListAsync(cancellationToken);

    public Task<ProviderConnection?> GetProviderConnectionAsync(
        Guid tenantId,
        string providerCode,
        CancellationToken cancellationToken) =>
        context.ProviderConnections
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.TenantId == tenantId && item.ProviderCode == providerCode,
                cancellationToken);

    public Task<ProviderSessionRecord?> GetProviderSessionAsync(
        Guid tenantId,
        Guid providerConnectionId,
        Guid actorId,
        CancellationToken cancellationToken) =>
        (from providerSession in context.ProviderSessions.AsNoTracking()
         join connection in context.ProviderConnections.AsNoTracking()
             on providerSession.ProviderConnectionId equals connection.Id
         where connection.TenantId == tenantId
               && connection.Id == providerConnectionId
               && providerSession.ActorId == actorId
         select providerSession).SingleOrDefaultAsync(cancellationToken);

    public Task<ProviderAuthFlow?> GetProviderAuthFlowByStateHashAsync(
        Guid tenantId,
        Guid actorId,
        string stateHash,
        CancellationToken cancellationToken) =>
        (from flow in context.ProviderAuthFlows.AsNoTracking()
         join connection in context.ProviderConnections.AsNoTracking()
             on flow.ProviderConnectionId equals connection.Id
         where connection.TenantId == tenantId
               && flow.ActorId == actorId
               && flow.StateHash == stateHash
         select flow).SingleOrDefaultAsync(cancellationToken);

    public async Task StartProviderAuthFlowAsync(
        Guid tenantId,
        Guid connectionId,
        ProviderAuthFlow flow,
        ProviderConnectionUpdate connectionUpdate,
        AuditEvent auditEvent,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var connection = await GetTrackedConnectionAsync(tenantId, connectionId, cancellationToken);
        ApplyConnectionUpdate(connection, connectionUpdate);
        await OverlayInventoryScopeHealthAsync(connection, connectionUpdate, cancellationToken);
        context.ProviderAuthFlows.Add(flow);
        context.AuditEvents.Add(auditEvent);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task CompleteProviderAuthFlowAsync(
        Guid tenantId,
        Guid connectionId,
        ProviderAuthFlow flow,
        ProviderSessionRecord session,
        ProviderConnectionUpdate connectionUpdate,
        AuditEvent auditEvent,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var connection = await GetTrackedConnectionAsync(tenantId, connectionId, cancellationToken);
        var trackedFlow = await context.ProviderAuthFlows.SingleAsync(
            item => item.Id == flow.Id
                    && item.ProviderConnectionId == connection.Id
                    && item.ActorId == flow.ActorId,
            cancellationToken);
        trackedFlow.Status = flow.Status;
        trackedFlow.CompletedAt = flow.CompletedAt;
        trackedFlow.EncryptedTransientState = null;
        trackedFlow.KeyId = null;
        ApplyConnectionUpdate(connection, connectionUpdate);
        await OverlayInventoryScopeHealthAsync(connection, connectionUpdate, cancellationToken);

        var trackedSession = await context.ProviderSessions.SingleOrDefaultAsync(
            item => item.Id == session.Id
                    && item.ProviderConnectionId == connection.Id
                    && item.ActorId == session.ActorId,
            cancellationToken);
        if (trackedSession is null)
        {
            context.ProviderSessions.Add(session);
        }
        else
        {
            trackedSession.AccountSubject = session.AccountSubject;
            trackedSession.ResourceAudience = session.ResourceAudience;
            trackedSession.GrantedScopesJson = session.GrantedScopesJson;
            trackedSession.ObservedRolesJson = session.ObservedRolesJson;
            trackedSession.EncryptedTokenCache = session.EncryptedTokenCache;
            trackedSession.CredentialReference = session.CredentialReference;
            trackedSession.KeyId = session.KeyId;
            trackedSession.Status = session.Status;
            trackedSession.ExpiresAt = session.ExpiresAt;
            trackedSession.LastUsedAt = session.LastUsedAt;
            trackedSession.UpdatedAt = session.UpdatedAt;
        }

        context.AuditEvents.Add(auditEvent);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task FailProviderAuthFlowAsync(
        Guid tenantId,
        Guid connectionId,
        ProviderAuthFlow flow,
        ProviderConnectionUpdate connectionUpdate,
        AuditEvent auditEvent,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var connection = await GetTrackedConnectionAsync(tenantId, connectionId, cancellationToken);
        var trackedFlow = await context.ProviderAuthFlows.SingleAsync(
            item => item.Id == flow.Id
                    && item.ProviderConnectionId == connection.Id
                    && item.ActorId == flow.ActorId,
            cancellationToken);
        trackedFlow.Status = flow.Status;
        trackedFlow.CompletedAt = flow.CompletedAt;
        trackedFlow.EncryptedTransientState = null;
        trackedFlow.KeyId = null;
        ApplyConnectionUpdate(connection, connectionUpdate);
        await OverlayInventoryScopeHealthAsync(connection, connectionUpdate, cancellationToken);
        context.AuditEvents.Add(auditEvent);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task UpdateProviderConnectionAsync(
        Guid tenantId,
        Guid connectionId,
        ProviderConnectionUpdate connectionUpdate,
        AuditEvent? auditEvent,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var connection = await GetTrackedConnectionAsync(tenantId, connectionId, cancellationToken);
        var effectiveUpdate = connection.Status is (
            "notConfigured"
            or "connecting"
            or "reauthenticationRequired"
            or "incompatible"
            or "disabled")
                ? connectionUpdate with { Status = connection.Status }
                : connectionUpdate;
        ApplyConnectionUpdate(connection, effectiveUpdate);
        await OverlayInventoryScopeHealthAsync(connection, effectiveUpdate, cancellationToken);
        if (auditEvent is not null)
        {
            context.AuditEvents.Add(auditEvent);
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task DisconnectProviderAsync(
        Guid tenantId,
        Guid connectionId,
        Guid actorId,
        ProviderConnectionUpdate connectionUpdate,
        AuditEvent auditEvent,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var connection = await GetTrackedConnectionAsync(tenantId, connectionId, cancellationToken);
        var sessions = await context.ProviderSessions
            .Where(item => item.ProviderConnectionId == connection.Id && item.ActorId == actorId)
            .ToListAsync(cancellationToken);
        foreach (var providerSession in sessions)
        {
            providerSession.EncryptedTokenCache = null;
            providerSession.CredentialReference = null;
            providerSession.KeyId = null;
            providerSession.Status = "revoked";
            providerSession.ExpiresAt = null;
            providerSession.UpdatedAt = connectionUpdate.UpdatedAt;
        }

        var pendingFlows = await context.ProviderAuthFlows
            .Where(item => item.ProviderConnectionId == connection.Id
                           && item.ActorId == actorId
                           && item.Status == "pending")
            .ToListAsync(cancellationToken);
        foreach (var pendingFlow in pendingFlows)
        {
            pendingFlow.Status = "cancelled";
            pendingFlow.CompletedAt = connectionUpdate.UpdatedAt;
            pendingFlow.EncryptedTransientState = null;
            pendingFlow.KeyId = null;
        }

        ApplyConnectionUpdate(connection, connectionUpdate);
        await OverlayInventoryScopeHealthAsync(connection, connectionUpdate, cancellationToken);
        context.AuditEvents.Add(auditEvent);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task ReplaceCapabilitiesAsync(
        Guid tenantId,
        Guid actorId,
        IReadOnlyList<CapabilityEvidence> capabilities,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var existing = await context.Capabilities
            .Where(item => item.TenantId == tenantId && item.ActorId == actorId)
            .ToListAsync(cancellationToken);
        context.Capabilities.RemoveRange(existing);
        context.Capabilities.AddRange(capabilities);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public Task<bool> HasManagedObjectsAsync(
        Guid tenantId,
        string providerCode,
        CancellationToken cancellationToken) =>
        context.ManagedObjects.AsNoTracking().AnyAsync(
            item => item.TenantId == tenantId && item.ProviderCode == providerCode,
            cancellationToken);

    public Task<bool> HasCachedCapabilityDataAsync(
        Guid tenantId,
        string providerCode,
        string capabilityCode,
        CancellationToken cancellationToken)
    {
        if (capabilityCode == McopConstants.LicenseReadCapability)
        {
            return context.LicenseSkus.AsNoTracking().AnyAsync(
                item => item.TenantId == tenantId
                    && item.ProviderCode == providerCode
                    && item.DeletedAt == null,
                cancellationToken);
        }

        string[]? objectTypes = capabilityCode switch
        {
            "entra.roles.read" => ["identity.directoryRole"],
            "entra.pim.read" => ["identity.roleAssignment", "identity.roleEligibility"],
            "entra.authMethods.read" => ["identity.authenticationRegistration"],
            "entra.guests.read" => ["identity.guest"],
            "entra.conditionalAccess.read" => ["identity.conditionalAccessPolicy"],
            "entra.accessReviews.read" => ["identity.accessReview"],
            "application.read" => ["identity.application", "identity.servicePrincipal"],
            "application.consent.read" => ["identity.delegatedConsentGrant", "identity.applicationConsentGrant"],
            "application.credentials.read" => ["identity.applicationCredential"],
            McopConstants.TeamsReadCapability => ["collaboration.team"],
            McopConstants.ChannelsReadCapability => ["collaboration.channel", "collaboration.channelMembership"],
            McopConstants.TeamsPolicyReadCapability => ["collaboration.teamPolicy"],
            McopConstants.SharePointReadCapability => ["collaboration.sharePointSite"],
            McopConstants.OneDriveReadCapability => ["collaboration.oneDriveAccount"],
            McopConstants.MailFlowReadCapability => ["exchange.transportRule", "exchange.inboundConnector", "exchange.outboundConnector"],
            McopConstants.AcceptedDomainReadCapability => ["exchange.acceptedDomain"],
            McopConstants.EmailAuthenticationReadCapability => ["exchange.dkimConfig", "exchange.emailAuthentication"],
            McopConstants.DnsHealthReadCapability => ["collaboration.dnsHealth"],
            McopConstants.CertificateHealthReadCapability => ["collaboration.certificateHealth"],
            McopConstants.ManagedDeviceReadCapability => ["device.managed"],
            McopConstants.DirectoryDeviceReadCapability => ["device.directory"],
            McopConstants.AutopilotDeviceReadCapability => ["device.autopilotIdentity"],
            McopConstants.DeviceComplianceReadCapability => ["device.compliancePolicy"],
            McopConstants.DeviceConfigurationReadCapability => ["device.configurationProfile"],
            McopConstants.DeviceApplicationReadCapability => ["device.application"],
            McopConstants.AzureRbacReadCapability => ["azure.roleAssignment"],
            McopConstants.AzurePolicyReadCapability => ["azure.policyAssignment"],
            McopConstants.AzureLocksReadCapability => ["azure.resourceLock"],
            McopConstants.AzureNetworkExposureReadCapability => ["azure.networkExposure"],
            McopConstants.AzureAdvisorReadCapability => ["azure.advisorRecommendation"],
            McopConstants.AzureBackupReadCapability => ["azure.backupProtection"],
            McopConstants.AzureHygieneReadCapability => ["azure.hygieneCandidate"],
            McopConstants.AzureBudgetsReadCapability => ["azure.budget"],
            McopConstants.AzureCostReadCapability => ["azure.costAllocation"],
            McopConstants.AzureOptimizationReadCapability => ["azure.optimizationProposal"],
            _ => null
        };
        return objectTypes is null
            ? HasManagedObjectsAsync(tenantId, providerCode, cancellationToken)
            : context.ManagedObjects.AsNoTracking().AnyAsync(
                item => item.TenantId == tenantId
                    && item.ProviderCode == providerCode
                    && objectTypes.Contains(item.ObjectType)
                    && item.DeletedAt == null,
                cancellationToken);
    }
}
