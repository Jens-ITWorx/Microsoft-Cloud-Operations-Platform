using Mcop.Domain;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Infrastructure;

public sealed class McopDbContext(DbContextOptions<McopDbContext> options) : DbContext(options)
{
    private static long sqliteAuditSequence = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;

    public DbSet<PlatformSetupState> PlatformSetupStates => Set<PlatformSetupState>();
    public DbSet<LocalPlatformCredential> LocalPlatformCredentials => Set<LocalPlatformCredential>();
    public DbSet<PlatformSessionRecord> PlatformSessions => Set<PlatformSessionRecord>();
    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<TenantAccessGrant> TenantAccessGrants => Set<TenantAccessGrant>();
    public DbSet<DelegatedAdminRelationship> DelegatedAdminRelationships => Set<DelegatedAdminRelationship>();
    public DbSet<WorkerZone> WorkerZones => Set<WorkerZone>();
    public DbSet<WorkerTenantAssignment> WorkerTenantAssignments => Set<WorkerTenantAssignment>();
    public DbSet<HybridDirectoryProfile> HybridDirectoryProfiles => Set<HybridDirectoryProfile>();
    public DbSet<PlatformUser> PlatformUsers => Set<PlatformUser>();
    public DbSet<ProviderConnection> ProviderConnections => Set<ProviderConnection>();
    public DbSet<ProviderAuthFlow> ProviderAuthFlows => Set<ProviderAuthFlow>();
    public DbSet<ProviderSessionRecord> ProviderSessions => Set<ProviderSessionRecord>();
    public DbSet<CapabilityEvidence> Capabilities => Set<CapabilityEvidence>();
    public DbSet<InventorySyncRun> InventorySyncRuns => Set<InventorySyncRun>();
    public DbSet<ProviderInventoryScopeHealth> ProviderInventoryScopeHealth => Set<ProviderInventoryScopeHealth>();
    public DbSet<DeltaCursor> DeltaCursors => Set<DeltaCursor>();
    public DbSet<ManagedObject> ManagedObjects => Set<ManagedObject>();
    public DbSet<ManagedRelationship> ManagedRelationships => Set<ManagedRelationship>();
    public DbSet<MockProviderUser> MockProviderUsers => Set<MockProviderUser>();
    public DbSet<MockProviderGroup> MockProviderGroups => Set<MockProviderGroup>();
    public DbSet<MockProviderMembership> MockProviderMemberships => Set<MockProviderMembership>();
    public DbSet<LicenseSkuInventory> LicenseSkus => Set<LicenseSkuInventory>();
    public DbSet<UserLicenseAssignment> UserLicenseAssignments => Set<UserLicenseAssignment>();
    public DbSet<MockProviderLicenseSku> MockProviderLicenseSkus => Set<MockProviderLicenseSku>();
    public DbSet<MockProviderLicenseAssignment> MockProviderLicenseAssignments => Set<MockProviderLicenseAssignment>();
    public DbSet<MockProviderMailbox> MockProviderMailboxes => Set<MockProviderMailbox>();
    public DbSet<MockProviderAzureResource> MockProviderAzureResources => Set<MockProviderAzureResource>();
    public DbSet<BulkLicenseRun> BulkLicenseRuns => Set<BulkLicenseRun>();
    public DbSet<BulkLicenseRow> BulkLicenseRows => Set<BulkLicenseRow>();
    public DbSet<WorkflowDefinition> WorkflowDefinitions => Set<WorkflowDefinition>();
    public DbSet<WorkflowPreview> WorkflowPreviews => Set<WorkflowPreview>();
    public DbSet<WorkflowRun> WorkflowRuns => Set<WorkflowRun>();
    public DbSet<WorkflowStepRun> WorkflowStepRuns => Set<WorkflowStepRun>();
    public DbSet<WorkflowStepAttempt> WorkflowStepAttempts => Set<WorkflowStepAttempt>();
    public DbSet<WorkflowConfirmation> WorkflowConfirmations => Set<WorkflowConfirmation>();
    public DbSet<Finding> Findings => Set<Finding>();
    public DbSet<FindingException> FindingExceptions => Set<FindingException>();
    public DbSet<ProtectedObject> ProtectedObjects => Set<ProtectedObject>();
    public DbSet<ActionPreview> ActionPreviews => Set<ActionPreview>();
    public DbSet<ActionConfirmation> ActionConfirmations => Set<ActionConfirmation>();
    public DbSet<ActionRun> ActionRuns => Set<ActionRun>();
    public DbSet<Job> Jobs => Set<Job>();
    public DbSet<JobEvent> JobEvents => Set<JobEvent>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<ChangeRecord> ChangeRecords => Set<ChangeRecord>();
    public DbSet<WorkerInstance> WorkerInstances => Set<WorkerInstance>();
    public DbSet<WorkerNonce> WorkerNonces => Set<WorkerNonce>();
    public DbSet<OperationalExport> OperationalExports => Set<OperationalExport>();
    public DbSet<ExportDownloadGrant> ExportDownloadGrants => Set<ExportDownloadGrant>();
    public DbSet<OperationalSchedule> OperationalSchedules => Set<OperationalSchedule>();
    public DbSet<MaintenanceWindow> MaintenanceWindows => Set<MaintenanceWindow>();
    public DbSet<ScheduleOccurrence> ScheduleOccurrences => Set<ScheduleOccurrence>();
    public DbSet<ApprovalRequest> ApprovalRequests => Set<ApprovalRequest>();
    public DbSet<OperationalTask> OperationalTasks => Set<OperationalTask>();
    public DbSet<OperationalNotification> OperationalNotifications => Set<OperationalNotification>();
    public DbSet<SavedView> SavedViews => Set<SavedView>();
    public DbSet<LifecyclePolicy> LifecyclePolicies => Set<LifecyclePolicy>();
    public DbSet<LifecycleRun> LifecycleRuns => Set<LifecycleRun>();
    public DbSet<SecurityIncident> SecurityIncidents => Set<SecurityIncident>();
    public DbSet<SecurityEvidenceArtifact> SecurityEvidenceArtifacts => Set<SecurityEvidenceArtifact>();
    public DbSet<SecurityEvidenceChainEvent> SecurityEvidenceChainEvents => Set<SecurityEvidenceChainEvent>();
    public DbSet<SecurityContainmentPreview> SecurityContainmentPreviews => Set<SecurityContainmentPreview>();
    public DbSet<SecurityContainmentRun> SecurityContainmentRuns => Set<SecurityContainmentRun>();
    public DbSet<ConfigurationSnapshot> ConfigurationSnapshots => Set<ConfigurationSnapshot>();
    public DbSet<ConfigurationBaseline> ConfigurationBaselines => Set<ConfigurationBaseline>();
    public DbSet<ConfigurationDrift> ConfigurationDrifts => Set<ConfigurationDrift>();
    public DbSet<ConfigurationRecoveryPreview> ConfigurationRecoveryPreviews => Set<ConfigurationRecoveryPreview>();
    public DbSet<ConfigurationRecoveryRun> ConfigurationRecoveryRuns => Set<ConfigurationRecoveryRun>();
    public DbSet<RecoveryPlaybookRun> RecoveryPlaybookRuns => Set<RecoveryPlaybookRun>();
    public DbSet<IntelligenceRun> IntelligenceRuns => Set<IntelligenceRun>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        if (Database.IsNpgsql())
        {
            modelBuilder.HasSequence<long>("audit_event_sequence", "audit");
        }

        modelBuilder.Entity<PlatformSetupState>(entity =>
        {
            entity.ToTable("setup_state", "platform");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => item.State);
            entity.Property(item => item.State).HasMaxLength(64);
            entity.Property(item => item.Profile).HasMaxLength(32);
            entity.Property(item => item.AuthenticationMode).HasMaxLength(32);
            entity.Property(item => item.ConfigurationJson).HasColumnType("jsonb");
            entity.Property(item => item.RowVersion).IsConcurrencyToken();
        });

        modelBuilder.Entity<LocalPlatformCredential>(entity =>
        {
            entity.ToTable("local_credentials", "platform");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => item.NormalizedEmail).IsUnique();
            entity.HasIndex(item => item.ActorId).IsUnique();
            entity.Property(item => item.NormalizedEmail).HasMaxLength(320);
            entity.Property(item => item.PasswordHash).HasMaxLength(1000);
        });

        modelBuilder.Entity<PlatformSessionRecord>(entity =>
        {
            entity.ToTable("sessions", "platform");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => item.SessionHash).IsUnique();
            entity.HasIndex(item => new { item.ActorId, item.RevokedAt, item.IdleExpiresAt });
            entity.Property(item => item.AuthenticationMethod).HasMaxLength(32);
            entity.Property(item => item.SessionHash).HasMaxLength(64);
            entity.Property(item => item.TenantContextVersion).IsConcurrencyToken();
        });

        modelBuilder.Entity<Tenant>(entity =>
        {
            entity.ToTable("tenants", "platform");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => item.ExternalTenantId).IsUnique();
            entity.Property(item => item.DisplayName).HasMaxLength(200);
            entity.Property(item => item.Mode).HasMaxLength(32);
            entity.Property(item => item.Status).HasMaxLength(32);
            entity.Property(item => item.EncryptionContextId).HasMaxLength(128);
            entity.Property(item => item.DataResidency).HasMaxLength(64);
        });

        modelBuilder.Entity<TenantAccessGrant>(entity =>
        {
            entity.ToTable("tenant_access_grants", "platform");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.ActorId, item.TenantId }).IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.Status, item.ExpiresAt });
            entity.Property(item => item.Status).HasMaxLength(32);
            entity.Property(item => item.DelegationModel).HasMaxLength(32);
            entity.Property(item => item.DomainScopesJson).HasColumnType("jsonb");
            entity.Property(item => item.ActionScopesJson).HasColumnType("jsonb");
            entity.Property(item => item.ResourceScopesJson).HasColumnType("jsonb");
            entity.HasOne<PlatformUser>()
                .WithMany()
                .HasForeignKey(item => item.ActorId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DelegatedAdminRelationship>(entity =>
        {
            entity.ToTable("delegated_admin_relationships", "platform");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.Model, item.ExternalRelationshipId }).IsUnique();
            entity.Property(item => item.Model).HasMaxLength(32);
            entity.Property(item => item.Status).HasMaxLength(32);
            entity.Property(item => item.RoleScopesJson).HasColumnType("jsonb");
            entity.Property(item => item.ResourceScopesJson).HasColumnType("jsonb");
            entity.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkerZone>(entity =>
        {
            entity.ToTable("worker_zones", "operations");
            entity.HasKey(item => item.Code);
            entity.Property(item => item.Code).HasMaxLength(64);
            entity.Property(item => item.DisplayName).HasMaxLength(200);
            entity.Property(item => item.ZoneType).HasMaxLength(32);
            entity.Property(item => item.Status).HasMaxLength(32);
            entity.Property(item => item.TrustPolicyJson).HasColumnType("jsonb");
        });

        modelBuilder.Entity<WorkerTenantAssignment>(entity =>
        {
            entity.ToTable("worker_tenant_assignments", "operations");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.WorkerId, item.TenantId, item.ProviderCode }).IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.Active });
            entity.Property(item => item.ProviderCode).HasMaxLength(64);
            entity.Property(item => item.OperationsJson).HasColumnType("jsonb");
            entity.HasOne<WorkerZone>()
                .WithMany()
                .HasForeignKey(item => item.ZoneCode)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<HybridDirectoryProfile>(entity =>
        {
            entity.ToTable("hybrid_directory_profiles", "platform");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => item.TenantId).IsUnique();
            entity.Property(item => item.ConnectorType).HasMaxLength(64);
            entity.Property(item => item.Status).HasMaxLength(32);
            entity.Property(item => item.DiagnosticsJson).HasColumnType("jsonb");
            entity.HasOne<WorkerZone>()
                .WithMany()
                .HasForeignKey(item => item.WorkerZoneCode)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PlatformUser>(entity =>
        {
            entity.ToTable("platform_users", "platform");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.Email }).IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.DirectoryExternalId }).IsUnique();
        });

        modelBuilder.Entity<CapabilityEvidence>(entity =>
        {
            entity.ToTable("capabilities", "platform");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.ActorId, item.Code }).IsUnique();
            entity.Property(item => item.RequiredConditionsJson).HasColumnType("jsonb");
            entity.Property(item => item.ObservedConditionsJson).HasColumnType("jsonb");
            entity.HasOne<ProviderConnection>()
                .WithMany()
                .HasForeignKey(item => item.ProviderConnectionId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<ProviderConnection>(entity =>
        {
            entity.ToTable("provider_connections", "platform");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.ProviderCode, item.AuthMode }).IsUnique();
            entity.Property(item => item.ProviderCode).HasMaxLength(64);
            entity.Property(item => item.AuthMode).HasMaxLength(32);
            entity.Property(item => item.Status).HasMaxLength(64);
            entity.Property(item => item.ConfigurationJson).HasColumnType("jsonb");
            entity.Property(item => item.HealthJson).HasColumnType("jsonb");
            entity.Property(item => item.ModuleOrApiVersionsJson).HasColumnType("jsonb");
            entity.Property(item => item.RowVersion).IsConcurrencyToken();
            entity.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ProviderAuthFlow>(entity =>
        {
            entity.ToTable("provider_auth_flows", "platform");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => item.StateHash).IsUnique();
            entity.HasIndex(item => new { item.Status, item.ExpiresAt });
            entity.HasOne<ProviderConnection>()
                .WithMany()
                .HasForeignKey(item => item.ProviderConnectionId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<PlatformUser>()
                .WithMany()
                .HasForeignKey(item => item.ActorId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ProviderSessionRecord>(entity =>
        {
            entity.ToTable("provider_sessions", "platform");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new
            {
                item.ProviderConnectionId,
                item.ActorId,
                item.AccountSubject,
                item.ResourceAudience
            }).IsUnique();
            entity.Property(item => item.GrantedScopesJson).HasColumnType("jsonb");
            entity.Property(item => item.ObservedRolesJson).HasColumnType("jsonb");
            entity.HasOne<ProviderConnection>()
                .WithMany()
                .HasForeignKey(item => item.ProviderConnectionId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<PlatformUser>()
                .WithMany()
                .HasForeignKey(item => item.ActorId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<InventorySyncRun>(entity =>
        {
            entity.ToTable("sync_runs", "inventory");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.ProviderCode, item.Scope, item.StartedAt });
            entity.HasIndex(item => new { item.Status, item.NextAttemptAt, item.StartedAt });
            entity.HasIndex(item => new { item.TenantId, item.ProviderCode, item.Status, item.LeaseExpiresAt });
            entity.HasIndex(item => new { item.TenantId, item.ProviderCode })
                .HasDatabaseName("IX_sync_runs_active_tenant_provider")
                .HasFilter("\"Status\" IN ('running', 'cancelRequested')")
                .IsUnique();
            entity.Property(item => item.LeaseOwner).HasMaxLength(200);
            entity.Property(item => item.CountsJson).HasColumnType("jsonb");
            entity.Property(item => item.ErrorsJson).HasColumnType("jsonb");
            entity.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformUser>()
                .WithMany()
                .HasForeignKey(item => item.RequestedBy)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ProviderInventoryScopeHealth>(entity =>
        {
            entity.ToTable("provider_scope_health", "inventory");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.ProviderConnectionId, item.Scope }).IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.ProviderCode, item.ConnectivityStatus });
            entity.Property(item => item.ProviderCode).HasMaxLength(64);
            entity.Property(item => item.Scope).HasMaxLength(128);
            entity.Property(item => item.ConnectivityStatus).HasMaxLength(32);
            entity.Property(item => item.HealthStatus).HasMaxLength(32);
            entity.Property(item => item.DiagnosticsJson).HasColumnType("jsonb");
            entity.Property(item => item.RowVersion).IsConcurrencyToken();
            entity.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ProviderConnection>()
                .WithMany()
                .HasForeignKey(item => item.ProviderConnectionId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<InventorySyncRun>()
                .WithMany()
                .HasForeignKey(item => item.LastRunId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<DeltaCursor>(entity =>
        {
            entity.ToTable("delta_cursors", "inventory");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.ProviderCode, item.Scope }).IsUnique();
            entity.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ManagedObject>(entity =>
        {
            entity.ToTable("managed_objects", "inventory");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.ProviderCode, item.ObjectType, item.ExternalId }).IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.ExternalId });
            entity.HasIndex(item => new { item.TenantId, item.CanonicalName });
            entity.HasIndex(item => new { item.TenantId, item.DisplayName });
            entity.HasIndex(item => new { item.TenantId, item.ObjectType, item.DisplayName });
            entity.Property(item => item.ProviderCode).HasMaxLength(64);
            entity.Property(item => item.DisplayName).HasMaxLength(300);
            entity.Property(item => item.CanonicalName).HasMaxLength(500);
            entity.Property(item => item.SearchDocument)
                .HasComputedColumnSql(
                    """lower("ExternalId" || ' ' || "DisplayName" || ' ' || coalesce("CanonicalName", ''))""",
                    stored: true);
            entity.Property(item => item.PropertiesJson).HasColumnType("jsonb");
            entity.Property(item => item.CoverageJson).HasColumnType("jsonb");
            entity.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ManagedRelationship>(entity =>
        {
            entity.ToTable("managed_relationships", "inventory");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new
            {
                item.TenantId,
                item.ProviderCode,
                item.SourceObjectId,
                item.TargetObjectId,
                item.RelationshipType,
                item.ProjectionType
            }).IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.SourceObjectId, item.RelationshipType });
            entity.Property(item => item.PropertiesJson).HasColumnType("jsonb");
            entity.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<MockProviderUser>(entity =>
        {
            entity.ToTable("mock_provider_users", "inventory");
            entity.HasKey(item => item.ObjectId);
            entity.HasIndex(item => new { item.TenantId, item.ExternalId }).IsUnique();
        });

        modelBuilder.Entity<MockProviderGroup>(entity =>
        {
            entity.ToTable("mock_provider_groups", "inventory");
            entity.HasKey(item => item.ObjectId);
            entity.HasIndex(item => new { item.TenantId, item.ExternalId }).IsUnique();
        });

        modelBuilder.Entity<MockProviderMembership>(entity =>
        {
            entity.ToTable("mock_provider_memberships", "inventory");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.GroupObjectId, item.MemberObjectId, item.Direct }).IsUnique();
        });

        modelBuilder.Entity<LicenseSkuInventory>(entity =>
        {
            entity.ToTable("license_skus", "inventory");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.ProviderCode, item.ExternalSkuId }).IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.SkuPartNumber });
            entity.Property(item => item.ServicePlansJson).HasColumnType("jsonb");
            entity.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<UserLicenseAssignment>(entity =>
        {
            entity.ToTable("user_license_assignments", "inventory");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new
            {
                item.TenantId,
                item.ProviderCode,
                item.UserObjectId,
                item.ExternalSkuId,
                item.IsDirect,
                item.AssignedByGroupExternalId
            }).IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.UserObjectId });
            entity.Property(item => item.DisabledPlanIdsJson).HasColumnType("jsonb");
            entity.Property(item => item.ServicePlanStatusesJson).HasColumnType("jsonb");
            entity.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ManagedObject>()
                .WithMany()
                .HasForeignKey(item => item.UserObjectId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<MockProviderLicenseSku>(entity =>
        {
            entity.ToTable("mock_provider_license_skus", "inventory");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.ExternalSkuId }).IsUnique();
            entity.Property(item => item.ServicePlansJson).HasColumnType("jsonb");
        });

        modelBuilder.Entity<MockProviderLicenseAssignment>(entity =>
        {
            entity.ToTable("mock_provider_license_assignments", "inventory");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new
            {
                item.TenantId,
                item.UserObjectId,
                item.ExternalSkuId,
                item.IsDirect,
                item.AssignedByGroupObjectId
            }).IsUnique();
            entity.Property(item => item.DisabledPlanIdsJson).HasColumnType("jsonb");
            entity.Property(item => item.ServicePlanStatusesJson).HasColumnType("jsonb");
        });

        modelBuilder.Entity<MockProviderMailbox>(entity =>
        {
            entity.ToTable("mock_provider_mailboxes", "inventory");
            entity.HasKey(item => item.ObjectId);
            entity.HasIndex(item => new { item.TenantId, item.ExternalId }).IsUnique();
            entity.Property(item => item.StateJson).HasColumnType("jsonb");
            entity.Property(item => item.DelegationsJson).HasColumnType("jsonb");
        });

        modelBuilder.Entity<MockProviderAzureResource>(entity =>
        {
            entity.ToTable("mock_provider_azure_resources", "inventory");
            entity.HasKey(item => item.ObjectId);
            entity.HasIndex(item => new { item.TenantId, item.ObjectType, item.ExternalId }).IsUnique();
            entity.Property(item => item.StateJson).HasColumnType("jsonb");
        });

        modelBuilder.Entity<BulkLicenseRun>(entity =>
        {
            entity.ToTable("bulk_license_runs", "operations");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.CreatedAt });
            entity.HasIndex(item => new { item.Status, item.UpdatedAt });
            entity.Property(item => item.MappingJson).HasColumnType("jsonb");
            entity.Property(item => item.OptionsJson).HasColumnType("jsonb");
            entity.Property(item => item.CountsJson).HasColumnType("jsonb");
        });

        modelBuilder.Entity<BulkLicenseRow>(entity =>
        {
            entity.ToTable("bulk_license_rows", "operations");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.BulkRunId, item.RowNumber }).IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.Status });
            entity.Property(item => item.InputJson).HasColumnType("jsonb");
            entity.Property(item => item.DisabledPlanIdsJson).HasColumnType("jsonb");
            entity.Property(item => item.CurrentStateJson).HasColumnType("jsonb");
            entity.Property(item => item.ProposedStateJson).HasColumnType("jsonb");
            entity.Property(item => item.ImpactJson).HasColumnType("jsonb");
            entity.Property(item => item.WarningsJson).HasColumnType("jsonb");
            entity.Property(item => item.BlockersJson).HasColumnType("jsonb");
            entity.HasOne<BulkLicenseRun>()
                .WithMany()
                .HasForeignKey(item => item.BulkRunId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkflowDefinition>(entity =>
        {
            entity.ToTable("workflow_definitions", "operations");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.Code, item.Version }).IsUnique();
            entity.Property(item => item.Code).HasMaxLength(64);
            entity.Property(item => item.Name).HasMaxLength(200);
            entity.Property(item => item.Risk).HasMaxLength(32);
            entity.Property(item => item.Availability).HasMaxLength(32);
            entity.Property(item => item.DefinitionJson).HasColumnType("jsonb");
            entity.Property(item => item.DefinitionHash).HasMaxLength(64);
        });

        modelBuilder.Entity<WorkflowPreview>(entity =>
        {
            entity.ToTable("workflow_previews", "operations");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.ActorId, item.CreatedAt });
            entity.HasIndex(item => item.Fingerprint);
            entity.Property(item => item.InputJson).HasColumnType("jsonb");
            entity.Property(item => item.SnapshotJson).HasColumnType("jsonb");
            entity.Property(item => item.StepPlanJson).HasColumnType("jsonb");
            entity.Property(item => item.ImpactJson).HasColumnType("jsonb");
            entity.Property(item => item.WarningsJson).HasColumnType("jsonb");
            entity.Property(item => item.GuardrailsJson).HasColumnType("jsonb");
            entity.HasOne<WorkflowDefinition>()
                .WithMany()
                .HasForeignKey(item => item.WorkflowDefinitionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WorkflowRun>(entity =>
        {
            entity.ToTable("workflow_runs", "operations");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.IdempotencyKey }).IsUnique();
            entity.HasIndex(item => new { item.Status, item.NextAttemptAt, item.UpdatedAt });
            entity.HasIndex(item => new { item.TenantId, item.CorrelationId });
            entity.Property(item => item.InputJson).HasColumnType("jsonb");
            entity.Property(item => item.StateJson).HasColumnType("jsonb");
            entity.Property(item => item.ReportJson).HasColumnType("jsonb");
            entity.Property(item => item.RowVersion).IsConcurrencyToken();
            entity.HasOne<WorkflowDefinition>()
                .WithMany()
                .HasForeignKey(item => item.WorkflowDefinitionId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<WorkflowPreview>()
                .WithMany()
                .HasForeignKey(item => item.PreviewId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WorkflowStepRun>(entity =>
        {
            entity.ToTable("workflow_step_runs", "operations");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.WorkflowRunId, item.StepId }).IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.Status, item.NextAttemptAt });
            entity.HasIndex(item => new { item.Status, item.LeaseExpiresAt });
            entity.Property(item => item.InputJson).HasColumnType("jsonb");
            entity.Property(item => item.OutputJson).HasColumnType("jsonb");
            entity.Property(item => item.LeaseId).HasMaxLength(64);
            entity.Property(item => item.LeaseOwner).HasMaxLength(128);
            entity.Property(item => item.CompletionFingerprint).HasMaxLength(64);
            entity.HasOne<WorkflowRun>()
                .WithMany()
                .HasForeignKey(item => item.WorkflowRunId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkflowStepAttempt>(entity =>
        {
            entity.ToTable("workflow_step_attempts", "operations");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.WorkflowStepRunId, item.Attempt }).IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.WorkflowRunId });
            entity.Property(item => item.EvidenceJson).HasColumnType("jsonb");
            entity.Property(item => item.LeaseId).HasMaxLength(64);
            entity.Property(item => item.LeaseOwner).HasMaxLength(128);
            entity.Property(item => item.CompletionFingerprint).HasMaxLength(64);
            entity.HasOne<WorkflowStepRun>()
                .WithMany()
                .HasForeignKey(item => item.WorkflowStepRunId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkflowConfirmation>(entity =>
        {
            entity.ToTable("workflow_confirmations", "operations");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => item.WorkflowPreviewId).IsUnique();
            entity.Property(item => item.EvidenceJson).HasColumnType("jsonb");
            entity.HasOne<WorkflowPreview>()
                .WithMany()
                .HasForeignKey(item => item.WorkflowPreviewId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Finding>(entity =>
        {
            entity.ToTable("findings", "governance");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.Fingerprint }).IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.Status, item.Severity, item.DueAt });
            entity.HasIndex(item => new { item.TenantId, item.TargetObjectId, item.RuleCode });
            entity.Property(item => item.TargetType).HasMaxLength(128);
            entity.Property(item => item.RuleCode).HasMaxLength(64);
            entity.Property(item => item.Fingerprint).HasMaxLength(64);
            entity.Property(item => item.Severity).HasMaxLength(32);
            entity.Property(item => item.Status).HasMaxLength(32);
            entity.Property(item => item.Title).HasMaxLength(300);
            entity.Property(item => item.EvidenceJson).HasColumnType("jsonb");
            entity.Property(item => item.RowVersion).IsConcurrencyToken();
            entity.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<FindingException>(entity =>
        {
            entity.ToTable("exceptions", "governance");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.FindingId, item.Status });
            entity.Property(item => item.Reason).HasMaxLength(1000);
            entity.Property(item => item.CompensatingControlsJson).HasColumnType("jsonb");
            entity.Property(item => item.Status).HasMaxLength(32);
            entity.HasOne<Finding>()
                .WithMany()
                .HasForeignKey(item => item.FindingId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ProtectedObject>(entity =>
        {
            entity.ToTable("protected_objects", "platform");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.ObjectId }).IsUnique();
        });

        modelBuilder.Entity<ActionPreview>(entity =>
        {
            entity.ToTable("action_previews", "operations");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.CreatedAt });
            entity.HasIndex(item => item.Fingerprint);
        });

        modelBuilder.Entity<ActionConfirmation>(entity =>
        {
            entity.ToTable("action_confirmations", "operations");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => item.PreviewId).IsUnique();
        });

        modelBuilder.Entity<ActionRun>(entity =>
        {
            entity.ToTable("action_runs", "operations");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.IdempotencyKey }).IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.CorrelationId });
        });

        modelBuilder.Entity<Job>(entity =>
        {
            entity.ToTable("jobs", "operations");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.Status, item.CreatedAt });
            entity.HasIndex(item => new { item.Status, item.NextAttemptAt, item.CreatedAt });
            entity.HasIndex(item => item.ActionRunId).IsUnique();
        });

        modelBuilder.Entity<JobEvent>(entity =>
        {
            entity.ToTable("job_events", "operations");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.JobId, item.Sequence }).IsUnique();
        });

        modelBuilder.Entity<AuditEvent>(entity =>
        {
            entity.ToTable("events", "audit");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.OccurredAt });
            entity.HasIndex(item => new { item.TenantId, item.CorrelationId });
            entity.HasIndex(item => new { item.TenantId, item.Sequence }).IsUnique();
            entity.Property(item => item.Sequence).ValueGeneratedOnAdd();
            if (Database.IsNpgsql())
            {
                entity.Property(item => item.Sequence)
                    .HasDefaultValueSql("nextval('audit.audit_event_sequence')");
            }
            entity.Property(item => item.PayloadJson).HasColumnType("text");
        });

        modelBuilder.Entity<ChangeRecord>(entity =>
        {
            entity.ToTable("change_records", "audit");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.CorrelationId });
        });

        modelBuilder.Entity<WorkerInstance>(entity =>
        {
            entity.ToTable("worker_instances", "operations");
            entity.HasKey(item => item.WorkerId);
        });

        modelBuilder.Entity<WorkerNonce>(entity =>
        {
            entity.ToTable("worker_auth_nonces", "operations");
            entity.HasKey(item => item.Nonce);
            entity.HasIndex(item => item.ExpiresAt);
        });

        modelBuilder.Entity<OperationalExport>(entity =>
        {
            entity.ToTable("exports", "operations");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.CreatedAt });
            entity.HasIndex(item => new { item.Status, item.CreatedAt });
            entity.HasIndex(item => new { item.TenantId, item.CorrelationId });
            entity.HasIndex(item => new { item.TenantId, item.IdempotencyKey }).IsUnique();
            entity.Property(item => item.SelectionJson).HasColumnType("jsonb");
            entity.Property(item => item.FieldsJson).HasColumnType("jsonb");
            entity.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformUser>()
                .WithMany()
                .HasForeignKey(item => item.RequestedBy)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ExportDownloadGrant>(entity =>
        {
            entity.ToTable("export_download_grants", "operations");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => item.TokenHash).IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.ExportId, item.ActorId });
            entity.HasOne<OperationalExport>()
                .WithMany()
                .HasForeignKey(item => item.ExportId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformUser>()
                .WithMany()
                .HasForeignKey(item => item.ActorId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<MaintenanceWindow>(entity =>
        {
            entity.ToTable("maintenance_windows", "operations");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.StartsAt, item.EndsAt });
            entity.Property(item => item.AppliesToJson).HasColumnType("jsonb");
            entity.Property(item => item.RowVersion).IsConcurrencyToken();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformUser>().WithMany().HasForeignKey(item => item.CreatedBy)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<OperationalSchedule>(entity =>
        {
            entity.ToTable("schedules", "operations");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.Name }).IsUnique();
            entity.HasIndex(item => new { item.Enabled, item.Status, item.NextRunAt });
            entity.Property(item => item.InputJson).HasColumnType("jsonb");
            entity.Property(item => item.RowVersion).IsConcurrencyToken();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformUser>().WithMany().HasForeignKey(item => item.CreatedBy)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<MaintenanceWindow>().WithMany().HasForeignKey(item => item.MaintenanceWindowId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ScheduleOccurrence>(entity =>
        {
            entity.ToTable("schedule_occurrences", "operations");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.ScheduleId, item.PlannedFor }).IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.Status, item.PlannedFor });
            entity.HasOne<OperationalSchedule>().WithMany().HasForeignKey(item => item.ScheduleId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ApprovalRequest>().WithMany().HasForeignKey(item => item.ApprovalId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ApprovalRequest>(entity =>
        {
            entity.ToTable("approval_requests", "operations");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.Status, item.ExpiresAt });
            entity.HasIndex(item => new { item.TenantId, item.TargetKind, item.TargetId, item.IntentHash });
            entity.HasOne<Tenant>().WithMany().HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformUser>().WithMany().HasForeignKey(item => item.RequesterId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformUser>().WithMany().HasForeignKey(item => item.ApproverId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<OperationalTask>(entity =>
        {
            entity.ToTable("tasks", "operations");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.SourceKey }).IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.Status, item.Priority, item.DueAt });
            entity.HasOne<Tenant>().WithMany().HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformUser>().WithMany().HasForeignKey(item => item.AssigneeId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<OperationalNotification>(entity =>
        {
            entity.ToTable("notifications", "operations");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.DedupeKey }).IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.Status, item.CreatedAt });
            entity.Property(item => item.AudienceJson).HasColumnType("jsonb");
            entity.HasOne<Tenant>().WithMany().HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformUser>().WithMany().HasForeignKey(item => item.RecipientId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SavedView>(entity =>
        {
            entity.ToTable("saved_views", "platform");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.OwnerId, item.DomainCode, item.Name }).IsUnique();
            entity.Property(item => item.FilterDefinitionJson).HasColumnType("jsonb");
            entity.Property(item => item.ColumnDefinitionJson).HasColumnType("jsonb");
            entity.Property(item => item.SortDefinitionJson).HasColumnType("jsonb");
            entity.Property(item => item.RowVersion).IsConcurrencyToken();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformUser>().WithMany().HasForeignKey(item => item.OwnerId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<LifecyclePolicy>(entity =>
        {
            entity.ToTable("lifecycle_policies", "operations");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.Name }).IsUnique();
            entity.HasIndex(item => new { item.Enabled, item.NextRunAt });
            entity.Property(item => item.RowVersion).IsConcurrencyToken();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformUser>().WithMany().HasForeignKey(item => item.CreatedBy)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<LifecycleRun>(entity =>
        {
            entity.ToTable("lifecycle_runs", "operations");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.Status, item.CreatedAt });
            entity.Property(item => item.CountsJson).HasColumnType("jsonb");
            entity.HasOne<LifecyclePolicy>().WithMany().HasForeignKey(item => item.LifecyclePolicyId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SecurityIncident>(entity =>
        {
            entity.ToTable("incidents", "security");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.Code }).IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.SourceType, item.SourceExternalId })
                .IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.Status, item.UpdatedAt });
            entity.Property(item => item.Code).HasMaxLength(64);
            entity.Property(item => item.Title).HasMaxLength(300);
            entity.Property(item => item.Severity).HasMaxLength(32);
            entity.Property(item => item.Status).HasMaxLength(32);
            entity.Property(item => item.SourceType).HasMaxLength(64);
            entity.Property(item => item.SourceExternalId).HasMaxLength(1000);
            entity.Property(item => item.Summary).HasMaxLength(4000);
            entity.Property(item => item.AffectedObjectsJson).HasColumnType("jsonb");
            entity.Property(item => item.ProviderReferencesJson).HasColumnType("jsonb");
            entity.Property(item => item.CorrelationId).HasMaxLength(128);
            entity.Property(item => item.RowVersion).IsConcurrencyToken();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformUser>().WithMany().HasForeignKey(item => item.CreatedBy)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformUser>().WithMany().HasForeignKey(item => item.OwnerId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SecurityEvidenceArtifact>(entity =>
        {
            entity.ToTable("evidence_artifacts", "security");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.IncidentId, item.CapturedAt });
            entity.HasIndex(item => new { item.TenantId, item.ContentHash });
            entity.Property(item => item.ArtifactType).HasMaxLength(64);
            entity.Property(item => item.Source).HasMaxLength(128);
            entity.Property(item => item.Classification).HasMaxLength(32);
            entity.Property(item => item.CaptureMethod).HasMaxLength(64);
            entity.Property(item => item.KeyId).HasMaxLength(128);
            entity.Property(item => item.ContentHash).HasMaxLength(64);
            entity.Property(item => item.MimeType).HasMaxLength(128);
            entity.Property(item => item.Purpose).HasMaxLength(500);
            entity.Property(item => item.CorrelationId).HasMaxLength(128);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<SecurityIncident>().WithMany().HasForeignKey(item => item.IncidentId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ManagedObject>().WithMany().HasForeignKey(item => item.TargetObjectId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformUser>().WithMany().HasForeignKey(item => item.CapturedBy)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SecurityEvidenceChainEvent>(entity =>
        {
            entity.ToTable("evidence_chain_events", "security");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.ArtifactId, item.Sequence })
                .IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.EventHash }).IsUnique();
            entity.Property(item => item.EventType).HasMaxLength(64);
            entity.Property(item => item.Purpose).HasMaxLength(500);
            entity.Property(item => item.PreviousHash).HasMaxLength(64);
            entity.Property(item => item.PayloadHash).HasMaxLength(64);
            entity.Property(item => item.EventHash).HasMaxLength(64);
            entity.Property(item => item.CorrelationId).HasMaxLength(128);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<SecurityEvidenceArtifact>().WithMany().HasForeignKey(item => item.ArtifactId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformUser>().WithMany().HasForeignKey(item => item.ActorId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SecurityContainmentPreview>(entity =>
        {
            entity.ToTable("containment_previews", "security");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.CreatedAt });
            entity.HasIndex(item => new { item.TenantId, item.Fingerprint });
            entity.Property(item => item.ActionCodesJson).HasColumnType("jsonb");
            entity.Property(item => item.ActionPreviewsJson).HasColumnType("jsonb");
            entity.Property(item => item.Fingerprint).HasMaxLength(64);
            entity.Property(item => item.ConfirmationText).HasMaxLength(500);
            entity.Property(item => item.Status).HasMaxLength(32);
            entity.Property(item => item.CorrelationId).HasMaxLength(128);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<SecurityIncident>().WithMany().HasForeignKey(item => item.IncidentId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ManagedObject>().WithMany().HasForeignKey(item => item.TargetObjectId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<SecurityEvidenceArtifact>().WithMany().HasForeignKey(item => item.EvidenceArtifactId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformUser>().WithMany().HasForeignKey(item => item.ActorId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SecurityContainmentRun>(entity =>
        {
            entity.ToTable("containment_runs", "security");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.IdempotencyKey }).IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.PreviewId }).IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.Status, item.CreatedAt });
            entity.Property(item => item.Status).HasMaxLength(32);
            entity.Property(item => item.IdempotencyKey).HasMaxLength(200);
            entity.Property(item => item.IntentHash).HasMaxLength(64);
            entity.Property(item => item.CorrelationId).HasMaxLength(128);
            entity.Property(item => item.FailureCode).HasMaxLength(128);
            entity.Property(item => item.SafeMessage).HasMaxLength(1000);
            entity.Property(item => item.RowVersion).IsConcurrencyToken();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<SecurityIncident>().WithMany().HasForeignKey(item => item.IncidentId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<SecurityContainmentPreview>().WithMany().HasForeignKey(item => item.PreviewId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ManagedObject>().WithMany().HasForeignKey(item => item.TargetObjectId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<SecurityEvidenceArtifact>().WithMany().HasForeignKey(item => item.EvidenceArtifactId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformUser>().WithMany().HasForeignKey(item => item.ActorId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ActionRun>().WithMany().HasForeignKey(item => item.RevokeActionRunId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ActionRun>().WithMany().HasForeignKey(item => item.DisableActionRunId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ConfigurationSnapshot>(entity =>
        {
            entity.ToTable("snapshots", "configuration");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.ProfileCode, item.CapturedAt });
            entity.HasIndex(item => new { item.TenantId, item.ProfileCode, item.ContentHash });
            entity.Property(item => item.ProfileCode).HasMaxLength(64);
            entity.Property(item => item.ProviderCode).HasMaxLength(64);
            entity.Property(item => item.SchemaVersion).HasMaxLength(64);
            entity.Property(item => item.SourceMode).HasMaxLength(64);
            entity.Property(item => item.Status).HasMaxLength(32);
            entity.Property(item => item.KeyId).HasMaxLength(128);
            entity.Property(item => item.ContentHash).HasMaxLength(64);
            entity.Property(item => item.RestoreSupport).HasMaxLength(64);
            entity.Property(item => item.ProviderState).HasMaxLength(64);
            entity.Property(item => item.CorrelationId).HasMaxLength(128);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformUser>().WithMany().HasForeignKey(item => item.CapturedBy)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ConfigurationBaseline>(entity =>
        {
            entity.ToTable("baselines", "configuration");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.ProfileCode, item.Name, item.Version })
                .IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.Status, item.ReviewAt });
            entity.Property(item => item.Name).HasMaxLength(200);
            entity.Property(item => item.ProfileCode).HasMaxLength(64);
            entity.Property(item => item.Status).HasMaxLength(32);
            entity.Property(item => item.ManifestJson).HasColumnType("jsonb");
            entity.Property(item => item.ManifestHash).HasMaxLength(64);
            entity.Property(item => item.ContentHash).HasMaxLength(64);
            entity.Property(item => item.CorrelationId).HasMaxLength(128);
            entity.Property(item => item.RowVersion).IsConcurrencyToken();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ConfigurationSnapshot>().WithMany().HasForeignKey(item => item.SourceSnapshotId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformUser>().WithMany().HasForeignKey(item => item.CreatedBy)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformUser>().WithMany().HasForeignKey(item => item.ApprovedBy)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ConfigurationDrift>(entity =>
        {
            entity.ToTable("drifts", "configuration");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.BaselineId, item.CurrentSnapshotId })
                .IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.Status, item.EvaluatedAt });
            entity.Property(item => item.Status).HasMaxLength(32);
            entity.Property(item => item.Classification).HasMaxLength(64);
            entity.Property(item => item.Risk).HasMaxLength(32);
            entity.Property(item => item.RestoreSupport).HasMaxLength(64);
            entity.Property(item => item.ChangesJson).HasColumnType("jsonb");
            entity.Property(item => item.DiffHash).HasMaxLength(64);
            entity.Property(item => item.CorrelationId).HasMaxLength(128);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ConfigurationBaseline>().WithMany().HasForeignKey(item => item.BaselineId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ConfigurationSnapshot>().WithMany().HasForeignKey(item => item.CurrentSnapshotId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformUser>().WithMany().HasForeignKey(item => item.EvaluatedBy)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ConfigurationRecoveryPreview>(entity =>
        {
            entity.ToTable("recovery_previews", "configuration");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.Fingerprint });
            entity.HasIndex(item => new { item.TenantId, item.Status, item.ExpiresAt });
            entity.Property(item => item.TargetIdsJson).HasColumnType("jsonb");
            entity.Property(item => item.CanaryIdsJson).HasColumnType("jsonb");
            entity.Property(item => item.ProviderVersionsJson).HasColumnType("jsonb");
            entity.Property(item => item.DiffHash).HasMaxLength(64);
            entity.Property(item => item.Fingerprint).HasMaxLength(64);
            entity.Property(item => item.ConfirmationText).HasMaxLength(500);
            entity.Property(item => item.Status).HasMaxLength(32);
            entity.Property(item => item.CorrelationId).HasMaxLength(128);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ConfigurationBaseline>().WithMany().HasForeignKey(item => item.BaselineId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ConfigurationSnapshot>().WithMany().HasForeignKey(item => item.CurrentSnapshotId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ConfigurationDrift>().WithMany().HasForeignKey(item => item.DriftId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformUser>().WithMany().HasForeignKey(item => item.ActorId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ConfigurationRecoveryRun>(entity =>
        {
            entity.ToTable("recovery_runs", "configuration");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.IdempotencyKey }).IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.Status, item.CreatedAt });
            entity.Property(item => item.Status).HasMaxLength(32);
            entity.Property(item => item.Stage).HasMaxLength(64);
            entity.Property(item => item.Scenario).HasMaxLength(64);
            entity.Property(item => item.IdempotencyKey).HasMaxLength(200);
            entity.Property(item => item.IntentHash).HasMaxLength(64);
            entity.Property(item => item.StepsJson).HasColumnType("jsonb");
            entity.Property(item => item.CompensationKeyId).HasMaxLength(128);
            entity.Property(item => item.ReportHash).HasMaxLength(64);
            entity.Property(item => item.FailureCode).HasMaxLength(128);
            entity.Property(item => item.SafeMessage).HasMaxLength(1000);
            entity.Property(item => item.CorrelationId).HasMaxLength(128);
            entity.Property(item => item.RowVersion).IsConcurrencyToken();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ConfigurationRecoveryPreview>().WithMany().HasForeignKey(item => item.PreviewId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ConfigurationBaseline>().WithMany().HasForeignKey(item => item.BaselineId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ConfigurationSnapshot>().WithMany().HasForeignKey(item => item.ResultSnapshotId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformUser>().WithMany().HasForeignKey(item => item.ActorId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ConfigurationRecoveryRun>().WithMany().HasForeignKey(item => item.RetryOfRunId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<RecoveryPlaybookRun>(entity =>
        {
            entity.ToTable("playbook_runs", "configuration");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.PlaybookCode, item.CreatedAt });
            entity.HasIndex(item => new { item.TenantId, item.Status, item.CreatedAt });
            entity.Property(item => item.PlaybookCode).HasMaxLength(64);
            entity.Property(item => item.Status).HasMaxLength(32);
            entity.Property(item => item.StepsJson).HasColumnType("jsonb");
            entity.Property(item => item.Result).HasMaxLength(64);
            entity.Property(item => item.ReportHash).HasMaxLength(64);
            entity.Property(item => item.CorrelationId).HasMaxLength(128);
            entity.Property(item => item.RowVersion).IsConcurrencyToken();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformUser>().WithMany().HasForeignKey(item => item.ActorId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<IntelligenceRun>(entity =>
        {
            entity.ToTable("runs", "intelligence");
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.TenantId, item.Kind, item.CreatedAt });
            entity.HasIndex(item => new { item.TenantId, item.Status, item.RetainUntil });
            entity.Property(item => item.Kind).HasMaxLength(64);
            entity.Property(item => item.SchemaVersion).HasMaxLength(64);
            entity.Property(item => item.EngineMode).HasMaxLength(32);
            entity.Property(item => item.Status).HasMaxLength(32);
            entity.Property(item => item.InputHash).HasMaxLength(64);
            entity.Property(item => item.IntentJson).HasColumnType("jsonb");
            entity.Property(item => item.OutputJson).HasColumnType("jsonb");
            entity.Property(item => item.GroundingJson).HasColumnType("jsonb");
            entity.Property(item => item.Classification).HasMaxLength(64);
            entity.Property(item => item.Uncertainty).HasMaxLength(32);
            entity.Property(item => item.ContentHash).HasMaxLength(64);
            entity.Property(item => item.CorrelationId).HasMaxLength(128);
            entity.Property(item => item.RowVersion).IsConcurrencyToken();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(item => item.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformUser>().WithMany().HasForeignKey(item => item.ActorId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }

    /// <summary>
    /// Aantal rijen dat via deze contextinstantie is weggeschreven. Pollende
    /// achtergrondlussen gebruiken dit als betrouwbaar "is er werk gedaan"-signaal
    /// zonder dat elke verwerkingsstap zijn eigen returncontract nodig heeft.
    /// </summary>
    public long PersistedMutationCount { get; private set; }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        EnforceAppendOnlyAudit();
        var written = base.SaveChanges(acceptAllChangesOnSuccess);
        PersistedMutationCount += written;
        return written;
    }

    public override async Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default)
    {
        EnforceAppendOnlyAudit();
        var written = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        PersistedMutationCount += written;
        return written;
    }

    private void EnforceAppendOnlyAudit()
    {
        if (Database.IsSqlite())
        {
            foreach (var entry in ChangeTracker.Entries<AuditEvent>()
                         .Where(entry => entry.State == EntityState.Added && entry.Entity.Sequence == 0))
            {
                entry.Entity.Sequence = Interlocked.Increment(ref sqliteAuditSequence);
            }
        }

        var invalidAuditChange = ChangeTracker.Entries<AuditEvent>()
            .Any(entry => entry.State is EntityState.Modified or EntityState.Deleted);
        var invalidChangeRecord = ChangeTracker.Entries<ChangeRecord>()
            .Any(entry => entry.State is EntityState.Modified or EntityState.Deleted);
        var invalidEvidenceChain = ChangeTracker.Entries<SecurityEvidenceChainEvent>()
            .Any(entry => entry.State is EntityState.Modified or EntityState.Deleted);
        var invalidApprovedBaseline = ChangeTracker.Entries<ConfigurationBaseline>()
            .Any(entry => entry.State is EntityState.Modified or EntityState.Deleted
                && string.Equals(
                    entry.OriginalValues.GetValue<string>(nameof(ConfigurationBaseline.Status)),
                    "approved",
                    StringComparison.Ordinal));
        var invalidTerminalIntelligenceRun = ChangeTracker.Entries<IntelligenceRun>()
            .Any(entry => entry.State is EntityState.Modified or EntityState.Deleted
                && entry.OriginalValues.GetValue<string>(nameof(IntelligenceRun.Status))
                    is "succeeded" or "failed" or "cancelled");
        if (invalidAuditChange
            || invalidChangeRecord
            || invalidEvidenceChain
            || invalidApprovedBaseline
            || invalidTerminalIntelligenceRun)
        {
            throw new InvalidOperationException(
                "Audit events, change records, evidence-chain events, approved configuration baselines and terminal intelligence runs are immutable.");
        }
    }
}
