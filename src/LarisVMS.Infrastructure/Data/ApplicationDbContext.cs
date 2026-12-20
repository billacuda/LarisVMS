using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using LarisVMS.Core.Entities;
using LarisVMS.Infrastructure.Security;

namespace LarisVMS.Infrastructure.Data;

public class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
    : IdentityDbContext<ApplicationUser>(options)
{
    // datetime2 has no Kind, so a value read back from SQL Server is DateTimeKind.Unspecified — left
    // alone, ToString("O") on it drops the trailing "Z", browsers then parse it as local time, and
    // every relative/absolute timestamp in the app is silently wrong by the local UTC offset. This
    // stamps every DateTime column as UTC on the way out of the database, once, for the whole model.
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        base.ConfigureConventions(configurationBuilder);
        configurationBuilder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
        configurationBuilder.Properties<DateTime?>().HaveConversion<NullableUtcDateTimeConverter>();
    }

    private sealed class UtcDateTimeConverter() : ValueConverter<DateTime, DateTime>(
        v => v,
        v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

    private sealed class NullableUtcDateTimeConverter() : ValueConverter<DateTime?, DateTime?>(
        v => v,
        v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);

    // ── Config / identity ────────────────────────────────────────────────────
    public DbSet<Setting> Settings => Set<Setting>();
    public DbSet<SettingOverride> SettingOverrides => Set<SettingOverride>();
    public DbSet<UserPreference> UserPreferences => Set<UserPreference>();
    public DbSet<Permission> Permissions => Set<Permission>();
    public DbSet<CameraAccess> CameraAccesses => Set<CameraAccess>();
    public DbSet<RoleProfile> RoleProfiles => Set<RoleProfile>();
    public DbSet<RoleAssignmentExpiry> RoleAssignmentExpiries => Set<RoleAssignmentExpiry>();
    public DbSet<AppVersion> AppVersions => Set<AppVersion>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<AuditChainState> AuditChainStates => Set<AuditChainState>();
    public DbSet<RegistrationCode> RegistrationCodes => Set<RegistrationCode>();
    public DbSet<CameraCertificatePin> CameraCertificatePins => Set<CameraCertificatePin>();
    public DbSet<BackupHistoryEntry> BackupHistoryEntries => Set<BackupHistoryEntry>();
    public DbSet<EmailSettings> EmailSettings => Set<EmailSettings>();
    public DbSet<EntraSsoSettings> EntraSsoSettings => Set<EntraSsoSettings>();
    public DbSet<GoogleSsoSettings> GoogleSsoSettings => Set<GoogleSsoSettings>();
    public DbSet<HomeAssistantSettings> HomeAssistantSettings => Set<HomeAssistantSettings>();
    public DbSet<ActiveDirectorySettings> ActiveDirectorySettings => Set<ActiveDirectorySettings>();
    public DbSet<AdGroupRoleLink> AdGroupRoleLinks => Set<AdGroupRoleLink>();
    public DbSet<AlertRule> AlertRules => Set<AlertRule>();
    public DbSet<AlertSubscription> AlertSubscriptions => Set<AlertSubscription>();
    public DbSet<PushSubscription> PushSubscriptions => Set<PushSubscription>();
    public DbSet<AlertDelivery> AlertDeliveries => Set<AlertDelivery>();
    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();

    // ── Cameras ──────────────────────────────────────────────────────────────
    public DbSet<Camera> Cameras => Set<Camera>();
    public DbSet<CameraGroup> CameraGroups => Set<CameraGroup>();
    public DbSet<CameraCapabilities> CameraCapabilities => Set<CameraCapabilities>();
    public DbSet<CameraStream> CameraStreams => Set<CameraStream>();

    // ── Nodes / recording ────────────────────────────────────────────────────
    public DbSet<Node> Nodes => Set<Node>();
    public DbSet<Segment> Segments => Set<Segment>();
    public DbSet<NodeBuildVersion> NodeBuildVersions => Set<NodeBuildVersion>();
    // Failover plan phase 2: standalone relay tier.
    public DbSet<MediaProxy> MediaProxies => Set<MediaProxy>();

    // ── Motion (M8) ──────────────────────────────────────────────────────────
    public DbSet<Zone> Zones => Set<Zone>();
    public DbSet<MotionSpan> MotionSpans => Set<MotionSpan>();
    public DbSet<TalkRecording> TalkRecordings => Set<TalkRecording>();
    public DbSet<ManualRecording> ManualRecordings => Set<ManualRecording>();
    public DbSet<ApiKeyPermission> ApiKeyPermissions => Set<ApiKeyPermission>();
    public DbSet<UserSession> UserSessions => Set<UserSession>();
    public DbSet<ActivityHourlyCount> ActivityHourlyCounts => Set<ActivityHourlyCount>();
    public DbSet<SiteMap> SiteMaps => Set<SiteMap>();
    public DbSet<CameraPlacement> CameraPlacements => Set<CameraPlacement>();
    public DbSet<CameraEvent> CameraEvents => Set<CameraEvent>();
    public DbSet<EventTagRule> EventTagRules => Set<EventTagRule>();
    public DbSet<ScheduleWindow> ScheduleWindows => Set<ScheduleWindow>();

    // ── Object detection ─────────────────────────────────────────────────────
    public DbSet<DetectedObjectCategory> DetectedObjectCategories => Set<DetectedObjectCategory>();
    public DbSet<DetectedObject> DetectedObjects => Set<DetectedObject>();
    public DbSet<Person> People => Set<Person>();
    public DbSet<Face> Faces => Set<Face>();
    public DbSet<PersonReferenceFace> PersonReferenceFaces => Set<PersonReferenceFace>();
    public DbSet<PersonMergeRedirect> PersonMergeRedirects => Set<PersonMergeRedirect>();
    public DbSet<AlertRulePerson> AlertRulePeople => Set<AlertRulePerson>();
    public DbSet<PersonActivityHourly> PersonActivityHourly => Set<PersonActivityHourly>();
    public DbSet<PersonPath> PersonPaths => Set<PersonPath>();
    public DbSet<FaceHeatDirtyHour> FaceHeatDirtyHours => Set<FaceHeatDirtyHour>();
    public DbSet<SpeedTrap> SpeedTraps => Set<SpeedTrap>();
    public DbSet<SpeedHourlyStat> SpeedHourlyStats => Set<SpeedHourlyStat>();
    public DbSet<SceneHeatHourly> SceneHeatHourlies => Set<SceneHeatHourly>();
    public DbSet<CameraSceneImage> CameraSceneImages => Set<CameraSceneImage>();

    // ── Tamper evidence ──────────────────────────────────────────────────────
    public DbSet<SigningKey> SigningKeys => Set<SigningKey>();
    public DbSet<SegmentChainHead> SegmentChainHeads => Set<SegmentChainHead>();
    public DbSet<ChainCheckpoint> ChainCheckpoints => Set<ChainCheckpoint>();
    public DbSet<ExportManifest> ExportManifests => Set<ExportManifest>();

    // ── Footage encryption ───────────────────────────────────────────────────
    public DbSet<FootageMasterKey> FootageMasterKeys => Set<FootageMasterKey>();
    public DbSet<FootageKey> FootageKeys => Set<FootageKey>();

    // ── Views (M6) ───────────────────────────────────────────────────────────
    public DbSet<View> Views => Set<View>();
    public DbSet<ViewFolder> ViewFolders => Set<ViewFolder>();
    public DbSet<ViewTreeGrant> ViewTreeGrants => Set<ViewTreeGrant>();

    // ── Export ───────────────────────────────────────────────────────────────
    // Items exposed alongside the parent, same as Segment/CameraStream get their own DbSet despite
    // being reachable via a Camera navigation too — ExportJobDispatcher and the completion-report
    // endpoint both need to query ExportJobItems directly, not always by walking down from a job.
    public DbSet<ExportJob> ExportJobs => Set<ExportJob>();
    public DbSet<ExportJobItem> ExportJobItems => Set<ExportJobItem>();

    // ── Bookmarks (M18) ──────────────────────────────────────────────────────
    public DbSet<Bookmark> Bookmarks => Set<Bookmark>();
    public DbSet<EvidenceLock> EvidenceLocks => Set<EvidenceLock>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        // Identity tokens hold the two-factor authenticator key and recovery codes; they're encrypted
        // like every other stored secret, so a copy of the database or a backup can't get past 2FA.
        builder.Entity<Microsoft.AspNetCore.Identity.IdentityUserToken<string>>(e =>
            e.Property(x => x.Value).HasConversion(new EncryptedNullableStringConverter()));

        // ── Setting ──────────────────────────────────────────────────────────
        builder.Entity<Setting>(e =>
        {
            e.Property(x => x.Key).HasMaxLength(250).IsRequired();
            e.HasIndex(x => x.Key).IsUnique();
            e.Property(x => x.Description).HasMaxLength(500);
        });

        // ── SettingOverride ──────────────────────────────────────────────────
        builder.Entity<SettingOverride>(e =>
        {
            e.Property(x => x.Key).HasMaxLength(250).IsRequired();
            e.HasIndex(x => new { x.Scope, x.ScopeId, x.Key }).IsUnique();
        });

        // ── UserPreference ───────────────────────────────────────────────────
        builder.Entity<UserPreference>(e =>
        {
            e.Property(x => x.UserId).HasMaxLength(450).IsRequired();
            e.Property(x => x.Key).HasMaxLength(250).IsRequired();
            e.HasIndex(x => new { x.UserId, x.Key }).IsUnique();
        });

        // ── Permission ───────────────────────────────────────────────────────
        builder.Entity<Permission>(e =>
        {
            e.Property(x => x.Resource).HasMaxLength(100).IsRequired();
            e.Property(x => x.Action).HasMaxLength(50).IsRequired();
            e.HasIndex(x => new { x.RoleId, x.Resource, x.Action }).IsUnique();
        });

        // ── CameraAccess ─────────────────────────────────────────────────────
        builder.Entity<CameraAccess>(e =>
        {
            e.Property(x => x.PrincipalId).HasMaxLength(450).IsRequired();
            e.HasIndex(x => new { x.PrincipalType, x.PrincipalId, x.ScopeType, x.ScopeId });
        });

        // ── RoleProfile (roles/permissions overhaul) ────────────────────────
        builder.Entity<RoleProfile>(e =>
        {
            e.HasKey(x => x.RoleId);
            e.Property(x => x.RoleId).HasMaxLength(450);
            e.Property(x => x.Tag).HasMaxLength(20).IsRequired();
            e.HasIndex(x => x.Tag).IsUnique();
        });

        // ── ApiKey (M20 pass 1) ──────────────────────────────────────────────
        builder.Entity<ApiKey>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.KeyHash).HasMaxLength(64).IsRequired();
            e.Property(x => x.KeyPrefix).HasMaxLength(20).IsRequired();
            e.Property(x => x.RoleId).HasMaxLength(450).IsRequired();
            e.HasIndex(x => x.KeyHash).IsUnique();
        });

        // ── RoleAssignmentExpiry (roles/permissions overhaul) ───────────────
        builder.Entity<RoleAssignmentExpiry>(e =>
        {
            e.Property(x => x.UserId).HasMaxLength(450).IsRequired();
            e.Property(x => x.RoleId).HasMaxLength(450).IsRequired();
            e.HasIndex(x => new { x.UserId, x.RoleId }).IsUnique();
            e.HasIndex(x => x.ExpiresAtUtc);
        });

        // ── AppVersion ───────────────────────────────────────────────────────
        builder.Entity<AppVersion>(e =>
        {
            e.Property(x => x.Notes).HasMaxLength(1000);
        });

        // ── AuditLog ─────────────────────────────────────────────────────────
        builder.Entity<AuditLog>(e =>
        {
            e.Property(x => x.Action).HasMaxLength(100).IsRequired();
            e.Property(x => x.UserName).HasMaxLength(256);
            e.Property(x => x.IpAddress).HasMaxLength(45);
            e.Property(x => x.PreviousHash).HasMaxLength(64).IsUnicode(false);
            e.Property(x => x.Hash).HasMaxLength(64).IsUnicode(false);
            e.HasIndex(x => x.OccurredAt);
        });

        builder.Entity<NodeBuildVersion>().Property(x => x.PublisherSignature).HasMaxLength(200).IsUnicode(false);

        // ── CameraCertificatePin ─────────────────────────────────────────────
        builder.Entity<CameraCertificatePin>(e =>
        {
            e.HasKey(x => x.Host);
            e.Property(x => x.Host).HasMaxLength(255).IsUnicode(false);
            e.Property(x => x.Thumbprint).HasMaxLength(64).IsUnicode(false).IsRequired();
        });

        // ── RegistrationCode ─────────────────────────────────────────────────
        builder.Entity<RegistrationCode>(e =>
        {
            e.Property(x => x.CodeHash).HasMaxLength(64).IsUnicode(false).IsRequired();
            e.HasIndex(x => x.CodeHash).IsUnique();
            e.Property(x => x.CreatedBy).HasMaxLength(256);
            e.Property(x => x.UsedBy).HasMaxLength(256);
            e.Property(x => x.UsedUtc).IsConcurrencyToken();
        });

        // ── AuditChainState (single row) ─────────────────────────────────────
        builder.Entity<AuditChainState>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Key).HasConversion(new StrictEncryptedStringConverter()).HasMaxLength(1000).IsRequired();
            e.Property(x => x.LastHash).HasMaxLength(64).IsUnicode(false).IsRequired();
            e.Property(x => x.PrunedThroughHash).HasMaxLength(64).IsUnicode(false);
            e.Property(x => x.Seal).HasMaxLength(64).IsUnicode(false).IsRequired();
        });

        // ── BackupHistoryEntry ───────────────────────────────────────────────
        builder.Entity<BackupHistoryEntry>(e =>
        {
            e.Property(x => x.TriggeredBy).HasMaxLength(20).IsRequired();
            e.Property(x => x.FilePath).HasMaxLength(500);
            e.Property(x => x.Error).HasMaxLength(2000);
            e.HasIndex(x => x.StartedAt);
        });

        // ── EmailSettings ────────────────────────────────────────────────────
        builder.Entity<EmailSettings>(e =>
        {
            e.Property(x => x.FromAddress).HasMaxLength(320).IsRequired();
            e.Property(x => x.FromName).HasMaxLength(200).IsRequired();
            e.Property(x => x.SmtpHost).HasMaxLength(255);
            e.Property(x => x.SmtpUsername).HasMaxLength(500);
            e.Property(x => x.SmtpPassword).HasConversion(new EncryptedNullableStringConverter()).HasMaxLength(500);
            e.Property(x => x.GraphTenantId).HasMaxLength(100);
            e.Property(x => x.GraphClientId).HasMaxLength(100);
            e.Property(x => x.GraphClientSecret).HasConversion(new EncryptedNullableStringConverter()).HasMaxLength(500);
            e.Property(x => x.GraphSharedMailbox).HasMaxLength(320);
            e.Property(x => x.GmailClientId).HasMaxLength(200);
            e.Property(x => x.GmailClientSecret).HasConversion(new EncryptedNullableStringConverter()).HasMaxLength(500);
            e.Property(x => x.GmailRefreshToken).HasConversion(new EncryptedNullableStringConverter()).HasMaxLength(500);
            e.Property(x => x.GmailEmailAddress).HasMaxLength(320);
            e.Property(x => x.LastModifiedBy).HasMaxLength(256);
        });

        // ── EntraSsoSettings (M20 pass 3) ────────────────────────────────────
        builder.Entity<EntraSsoSettings>(e =>
        {
            e.Property(x => x.TenantId).HasMaxLength(100);
            e.Property(x => x.ClientId).HasMaxLength(100);
            e.Property(x => x.ClientSecret).HasConversion(new EncryptedNullableStringConverter()).HasMaxLength(500);
            e.Property(x => x.LastModifiedBy).HasMaxLength(256);
        });

        // ── GoogleSsoSettings ────────────────────────────────────────────────
        builder.Entity<GoogleSsoSettings>(e =>
        {
            e.Property(x => x.ClientId).HasMaxLength(200);
            e.Property(x => x.ClientSecret).HasConversion(new EncryptedNullableStringConverter()).HasMaxLength(500);
            e.Property(x => x.AllowedDomains).HasMaxLength(2000);
            e.Property(x => x.LastModifiedBy).HasMaxLength(256);
        });

        // ── HomeAssistantSettings ────────────────────────────────────────────
        builder.Entity<HomeAssistantSettings>(e =>
        {
            e.Property(x => x.BrokerHost).HasMaxLength(255);
            e.Property(x => x.Username).HasMaxLength(256);
            e.Property(x => x.Password).HasConversion(new EncryptedNullableStringConverter()).HasMaxLength(500);
            e.Property(x => x.TopicPrefix).HasMaxLength(100);
            e.Property(x => x.DiscoveryPrefix).HasMaxLength(100);
            e.Property(x => x.RoleId).HasMaxLength(450);
            e.Property(x => x.LastModifiedBy).HasMaxLength(256);
        });

        // ── Active Directory ─────────────────────────────────────────────────
        builder.Entity<ActiveDirectorySettings>(e =>
        {
            e.Property(x => x.Domain).HasMaxLength(255);
            e.Property(x => x.ServiceAccountUsername).HasMaxLength(256);
            e.Property(x => x.ServiceAccountPassword).HasConversion(new EncryptedNullableStringConverter()).HasMaxLength(500);
            e.Property(x => x.LastSyncError).HasMaxLength(2000);
            e.Property(x => x.LastSyncSummary).HasMaxLength(500);
            e.Property(x => x.LastModifiedBy).HasMaxLength(256);
            e.Ignore(x => x.Port);
        });
        builder.Entity<AdGroupRoleLink>(e =>
        {
            e.Property(x => x.GroupSid).HasMaxLength(184).IsRequired();
            e.Property(x => x.GroupName).HasMaxLength(256).IsRequired();
            e.Property(x => x.RoleId).HasMaxLength(450).IsRequired();
            e.Property(x => x.CreatedBy).HasMaxLength(256);
            e.HasIndex(x => new { x.GroupSid, x.RoleId }).IsUnique();
            e.HasOne<Microsoft.AspNetCore.Identity.IdentityRole>().WithMany()
                .HasForeignKey(x => x.RoleId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── AlertRule / AlertDelivery ────────────────────────────────────────
        builder.Entity<AlertRule>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.LastModifiedBy).HasMaxLength(256);
            e.Property(x => x.CategoryFilter).HasMaxLength(100);
            e.Property(x => x.LabelFilter).HasMaxLength(100);
            e.Property(x => x.ColorFilter).HasMaxLength(20);
            e.Property(x => x.OwnerUserId).HasMaxLength(450);
            e.Property(x => x.TimeZoneId).HasMaxLength(100);
            e.HasIndex(x => x.OwnerUserId);
        });
        builder.Entity<AlertSubscription>(e =>
        {
            e.Property(x => x.UserId).HasMaxLength(450).IsRequired();
            e.Property(x => x.CreatedBy).HasMaxLength(256);
            e.HasOne(x => x.AlertRule).WithMany(r => r.Subscriptions)
                .HasForeignKey(x => x.AlertRuleId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.AlertRuleId, x.UserId }).IsUnique();
            e.HasIndex(x => x.UserId);
        });
        builder.Entity<PushSubscription>(e =>
        {
            e.Property(x => x.UserId).HasMaxLength(450).IsRequired();
            // Indexed: stays under SQL Server's 1700-byte key limit (MariaDB's is smaller — see
            // ConfigureForMariaDb). The API accepts up to 768 characters, which fits both.
            e.Property(x => x.Endpoint).HasMaxLength(800).IsRequired();
            e.Property(x => x.P256dh).HasMaxLength(200);
            e.Property(x => x.Auth).HasMaxLength(100);
            e.Property(x => x.DeviceLabel).HasMaxLength(200);
            e.HasIndex(x => x.Endpoint).IsUnique();
            e.HasIndex(x => x.UserId);
        });
        builder.Entity<AlertDelivery>(e =>
        {
            e.Property(x => x.ConfigJson).HasConversion(new EncryptedNullableStringConverter()).HasMaxLength(2000);
            e.HasOne(x => x.AlertRule).WithMany(r => r.Deliveries)
                .HasForeignKey(x => x.AlertRuleId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── Bookmark ─────────────────────────────────────────────────────────
        builder.Entity<Bookmark>(e =>
        {
            e.Property(x => x.Note).HasMaxLength(1000).IsRequired();
            e.Property(x => x.CreatedByUserId).HasMaxLength(450).IsRequired();
            e.Property(x => x.CreatedByUserName).HasMaxLength(256);
            e.HasIndex(x => new { x.CameraId, x.TimestampUtc });
        });

        // ── EvidenceLock ─────────────────────────────────────────────────────
        // Restrict, not cascade: a camera with locked footage can't be deleted (CameraService.DeleteAsync
        // refuses while any lock still protects), and released locks stay as history.
        builder.Entity<EvidenceLock>(e =>
        {
            e.Property(x => x.Reason).HasMaxLength(500).IsRequired();
            e.Property(x => x.CreatedByUserId).HasMaxLength(450).IsRequired();
            e.Property(x => x.CreatedByUserName).HasMaxLength(256);
            e.Property(x => x.RemovedByUserId).HasMaxLength(450);
            e.Property(x => x.RemovedByUserName).HasMaxLength(256);
            e.Property(x => x.RemovalReason).HasMaxLength(500);
            e.HasOne(x => x.Camera).WithMany().HasForeignKey(x => x.CameraId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.CameraId, x.FromUtc, x.ToUtc });
        });

        // ── CameraGroup ──────────────────────────────────────────────────────
        builder.Entity<CameraGroup>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.MaterializedPath).HasMaxLength(1000).IsRequired();
            e.HasOne(x => x.Parent).WithMany(x => x.Children)
                .HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.Restrict);
        });

        // ── Camera ───────────────────────────────────────────────────────────
        var encryptedNullable = new EncryptedNullableStringConverter();
        builder.Entity<Camera>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.Host).HasMaxLength(255).IsRequired();
            e.Property(x => x.DeviceServiceUri).HasMaxLength(500).IsRequired();
            e.Ignore(x => x.IsRtspOnly);
            e.Property(x => x.Username).HasConversion(encryptedNullable).HasMaxLength(500);
            e.Property(x => x.Password).HasConversion(encryptedNullable).HasMaxLength(500);
            e.Property(x => x.Manufacturer).HasMaxLength(200);
            e.Property(x => x.Model).HasMaxLength(200);
            e.Property(x => x.FirmwareVersion).HasMaxLength(100);
            e.Property(x => x.SerialNumber).HasMaxLength(100);
            // Same 200 as CameraStream.ProfileToken — both are ONVIF device-assigned identifier
            // strings, not free text.
            e.Property(x => x.VideoSourceToken).HasMaxLength(200);
            // ICameraIntegrationProvider.Key — a short stable slug like "dahua-cgi", not free text.
            e.Property(x => x.IntegrationKey).HasMaxLength(100);
            // Detection/hardware-acceleration overhaul, pass 0: explicit DB-level default, not left
            // to EF's own convention (which would otherwise backfill every *existing* camera's new
            // column with bool's CLR default, false) — this field's whole point is "every camera
            // keeps today's behavior on upgrade," which requires every already-existing row to land
            // on true, not just new Camera objects going forward (those already get true from the
            // entity's own property initializer regardless of this).
            e.Property(x => x.ServerMotionEnabled).HasDefaultValue(true);
            e.HasOne(x => x.Node).WithMany(n => n.Cameras)
                .HasForeignKey(x => x.NodeId).OnDelete(DeleteBehavior.SetNull);
            // Failover plan phase 3: per-camera backup-node override. No navigation property and
            // NoAction — same reasoning as Node's own primary/backup proxy FKs; deleting a node that
            // some camera names as its override just leaves a dangling id the resolver treats as
            // "no override" (it looks the node up and finds nothing).
            e.HasOne<Node>().WithMany()
                .HasForeignKey(x => x.BackupNodeIdOverride).OnDelete(DeleteBehavior.NoAction);
            e.HasIndex(x => x.Name);
            // Many-to-many, EF-managed shadow join table — a camera can belong to any number of
            // groups (CameraGroupPolicy enforces they all share one Site at the application layer).
            // No explicit join entity: the relationship carries no columns of its own.
            e.HasMany(x => x.Groups).WithMany(g => g.Cameras)
                .UsingEntity(j => j.ToTable("CameraGroupMemberships"));
        });

        // ── CameraCapabilities (1:1 with Camera) ────────────────────────────
        builder.Entity<CameraCapabilities>(e =>
        {
            e.HasKey(x => x.CameraId);
            e.HasOne(x => x.Camera).WithOne(c => c.Capabilities)
                .HasForeignKey<CameraCapabilities>(x => x.CameraId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── CameraStream ─────────────────────────────────────────────────────
        builder.Entity<CameraStream>(e =>
        {
            e.Property(x => x.RtspUri).HasMaxLength(1000).IsRequired();
            e.Property(x => x.ProfileToken).HasMaxLength(200).IsRequired();
            e.Property(x => x.Codec).HasMaxLength(50);
            e.Property(x => x.AudioCodec).HasMaxLength(50);
            e.Property(x => x.CustomName).HasMaxLength(200);
            e.HasOne(x => x.Camera).WithMany(c => c.Streams)
                .HasForeignKey(x => x.CameraId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.CameraId, x.Role });
        });

        // ── Node ─────────────────────────────────────────────────────────────
        builder.Entity<Node>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.StorageRootPath).HasMaxLength(500);
            e.Property(x => x.ArchiveRootPath).HasMaxLength(500);
            e.Property(x => x.ApiKeyHash).HasMaxLength(200).IsRequired();
            e.Property(x => x.PreviousApiKeyHash).HasMaxLength(200);
            // Failover plan phase 5a: a base64-encoded 16-byte rolling value — 24 chars, 64 is slack.
            // Not encrypted (short-lived, no standalone value), same as dploid's Agent.CheckInNonce.
            e.Property(x => x.CheckInNonce).HasMaxLength(64);
            e.Property(x => x.Version).HasMaxLength(50);
            e.Property(x => x.Platform).HasMaxLength(50);
            e.Property(x => x.LastIpAddress).HasMaxLength(64);
            e.Property(x => x.MediaSigningKey).HasConversion(new EncryptedNullableStringConverter()).HasMaxLength(500);
            // Plenty for a JSON array of up to 8 short encoder names (FfmpegCapabilityProber.KnownEncoders) — not a secret, no encryption needed.
            e.Property(x => x.DetectedEncodersJson).HasMaxLength(500);
            // Plenty for a JSON array of the (at most 7: three GPU vendors plus four AI accelerator
            // modules, ~70 characters) AiAccelerator names AccelCapabilityProber can ever report —
            // not a secret, no encryption needed.
            e.Property(x => x.DetectedAcceleratorsJson).HasMaxLength(200);
            // Failover plan phase 1: direct-to-node client HTTPS endpoint. Only the pfx password is a
            // secret (encrypted, same as MediaSigningKey); a path and an FQDN are not.
            e.Property(x => x.DirectStreamingMode).HasMaxLength(20);
            e.Property(x => x.ClientEndpointHost).HasMaxLength(253);
            e.Property(x => x.ClientCertPfxPath).HasMaxLength(500);
            e.Property(x => x.ClientCertPfxPassword).HasConversion(new EncryptedNullableStringConverter()).HasMaxLength(500);
            e.Property(x => x.ClientEndpointLastError).HasMaxLength(500);
            e.Property(x => x.ClientEndpointCertSha256).HasMaxLength(64);

            // Failover plan phase 2: primary/backup media proxy. NoAction — two nullable FKs from one
            // table to another trip SQL Server's "multiple cascade paths" check; ProxyService.DeleteAsync
            // nulls both columns explicitly before removing a proxy.
            e.HasOne(x => x.PrimaryProxy).WithMany(p => p.PrimaryForNodes)
                .HasForeignKey(x => x.PrimaryProxyId).OnDelete(DeleteBehavior.NoAction);
            e.HasOne(x => x.BackupProxy).WithMany(p => p.BackupForNodes)
                .HasForeignKey(x => x.BackupProxyId).OnDelete(DeleteBehavior.NoAction);

            // Failover plan phase 3: recording failover to a backup node. Self-referencing nullable
            // FK — NoAction for the same multiple-cascade-paths reason as the proxy FKs above; a node
            // delete leaves any BackupNodeId pointing at it dangling, and the resolver treats an
            // unresolvable backup id as "no backup".
            e.Property(x => x.MaintenanceBy).HasMaxLength(256);
            // A JSON object of this node's outgoing quorum votes — one entry per node it backs up,
            // each a small { running, checkedAt, detail }. Not a secret; a stale-tolerant opinion.
            e.Property(x => x.PartnerHealthReportsJson).HasMaxLength(4000);
            e.HasOne(x => x.BackupNode).WithMany()
                .HasForeignKey(x => x.BackupNodeId).OnDelete(DeleteBehavior.NoAction);
        });

        // ── MediaProxy (failover plan phase 2) ───────────────────────────────
        builder.Entity<MediaProxy>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.Host).HasMaxLength(253).IsRequired();
            e.Property(x => x.ApiKeyHash).HasMaxLength(200).IsRequired();
            e.Property(x => x.PreviousApiKeyHash).HasMaxLength(200);
            e.Property(x => x.CheckInNonce).HasMaxLength(64);
            e.Property(x => x.CertPfxPath).HasMaxLength(500);
            e.Property(x => x.Platform).HasMaxLength(50);
            // Only the pfx password is a secret — encrypted like Node.MediaSigningKey.
            e.Property(x => x.CertPfxPassword).HasConversion(new EncryptedNullableStringConverter()).HasMaxLength(500);
            e.Property(x => x.Version).HasMaxLength(50);
            e.Property(x => x.LastIpAddress).HasMaxLength(64);
            e.Property(x => x.LastError).HasMaxLength(500);
            // Failover plan phase 3: this proxy's outgoing quorum votes, same JSON shape as
            // Node.PartnerHealthReportsJson.
            e.Property(x => x.NodeHealthReportsJson).HasMaxLength(4000);
        });

        // ── Segment ──────────────────────────────────────────────────────────
        // Clustered on (CameraId, StartUtc) ahead of the M4 date-partitioning work the plan calls
        // for on this table — playback/timeline queries are always "this camera, this time range",
        // so this ordering is right regardless of when partitioning lands.
        builder.Entity<Segment>(e =>
        {
            // 450 chars (900 bytes as nvarchar) is SQL Server's max key size for an index, not an
            // arbitrary choice — comfortably fits a real path (UNC share + camera GUID + timestamp
            // filename is ~90 chars) while staying under that limit for the unique index below.
            e.Property(x => x.FilePath).HasMaxLength(450).IsRequired();
            e.Property(x => x.Codec).HasMaxLength(50);
            e.Property(x => x.ContentSha256).HasMaxLength(64);
            e.Property(x => x.PrevChainHash).HasMaxLength(64);
            e.Property(x => x.ChainHash).HasMaxLength(64);
            e.Property(x => x.StorageTier).HasConversion<byte>();
            e.HasOne(x => x.Camera).WithMany()
                .HasForeignKey(x => x.CameraId).OnDelete(DeleteBehavior.Cascade);
            // Id stays the primary key (uniqueness, FK targets) but is deliberately non-clustered —
            // the clustered index is (CameraId, StartUtc) instead, since every real query here is
            // "this camera, this time range", not "this Id".
            e.HasKey(x => x.Id).IsClustered(false);
            e.HasIndex(x => new { x.CameraId, x.StartUtc }).IsClustered();
            // Backstop against duplicate segment reports (a node restart mid-session re-scanning its
            // output directory with no memory of what it already reported is the scenario the
            // in-session HashSet in RecordingSession can't cover) — NodeService.RecordSegmentsAsync
            // catches the resulting constraint violation and skips the duplicate rather than losing
            // the rest of the batch.
            e.HasIndex(x => x.FilePath).IsUnique();
            // Archive-storage: the archive-expiry sweep and the per-node tier tallies both ask
            // "which of this camera's segments are on the archive tier" — this keeps that off the
            // clustered (CameraId, StartUtc) index without disturbing it.
            // SizeBytes included so per-camera storage totals read only this index.
            e.HasIndex(x => new { x.CameraId, x.StorageTier }).IncludeProperties(x => x.SizeBytes);
            // "Which cameras does this node hold footage for" — asked by every node's config fetch
            // (orphaned cameras) and expired-footage poll, which scanned the whole table without it.
            e.HasIndex(x => new { x.NodeId, x.CameraId });
            // Bytes written (primary) and archived per node over the last day — the storage
            // days-remaining estimates.
            e.HasIndex(x => new { x.StorageTier, x.StartUtc }).IncludeProperties(x => new { x.NodeId, x.SizeBytes });
            e.HasIndex(x => new { x.StorageTier, x.ArchivedAt }).IncludeProperties(x => new { x.NodeId, x.SizeBytes });
            // Pass 2c: TimelineService.GetSnapshotsAsync's footage-overlap guard needs "does a
            // segment for this camera end after some threshold" — the clustered (CameraId, StartUtc)
            // index alone forces a large scan of a camera's whole segment history per row to answer
            // that (confirmed live: a query timeout under real data volume). This index lets that
            // check seek straight to the tail of a camera's segment history instead.
            e.HasIndex(x => new { x.CameraId, x.EndUtc });
        });

        // ── NodeBuildVersion ─────────────────────────────────────────────────
        builder.Entity<NodeBuildVersion>(e =>
        {
            e.Property(x => x.Version).HasMaxLength(50).IsRequired();
            e.Property(x => x.Platform).HasMaxLength(50).IsRequired();
            e.Property(x => x.FilePath).HasMaxLength(500).IsRequired();
            e.Property(x => x.Sha256).HasMaxLength(64).IsRequired();
            e.Property(x => x.VisionFilePath).HasMaxLength(500);
            e.Property(x => x.VisionSha256).HasMaxLength(64);
            e.Property(x => x.BackendsFilePath).HasMaxLength(500);
            e.Property(x => x.BackendsSha256).HasMaxLength(64);
            e.Property(x => x.BackendsStamp).HasMaxLength(64);
            e.Property(x => x.BackendsPublisherSignature).HasMaxLength(200).IsUnicode(false);
            e.Property(x => x.Notes).HasMaxLength(1000);
            e.Property(x => x.ApprovedBy).HasMaxLength(256);
            // What GetLatestForPlatformAsync queries on every heartbeat from every checked-in node —
            // small table, but this is the hot path.
            e.HasIndex(x => new { x.Platform, x.UploadedAt });
        });

        // ── View ─────────────────────────────────────────────────────────────
        builder.Entity<View>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.OwnerId).HasMaxLength(450).IsRequired();
            e.Property(x => x.RoleId).HasMaxLength(450);
            e.Property(x => x.LayoutJson).IsRequired();
            e.HasIndex(x => x.OwnerId);
            e.HasIndex(x => x.RoleId);
            e.HasIndex(x => x.FolderId);
        });

        builder.Entity<ViewFolder>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.RoleId).HasMaxLength(450);
            e.Property(x => x.UserId).HasMaxLength(450);
            e.Property(x => x.CreatedBy).HasMaxLength(256);
            e.HasIndex(x => x.RoleId);
            e.HasIndex(x => x.UserId);
            e.HasIndex(x => x.ParentId);
        });

        builder.Entity<ViewTreeGrant>(e =>
        {
            e.Property(x => x.OwnerRoleId).HasMaxLength(450).IsRequired();
            e.Property(x => x.GrantedRoleId).HasMaxLength(450).IsRequired();
            e.Property(x => x.CreatedBy).HasMaxLength(256);
            e.HasIndex(x => new { x.OwnerRoleId, x.GrantedRoleId }).IsUnique();
            e.HasIndex(x => x.GrantedRoleId);
        });

        // ── Zone (M8) ────────────────────────────────────────────────────────
        builder.Entity<Zone>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.PolygonJson).IsRequired();
            e.HasOne(x => x.Camera).WithMany()
                .HasForeignKey(x => x.CameraId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.CameraId, x.Kind });
        });

        // ── SiteMap / CameraPlacement (Map page) ─────────────────────────────
        builder.Entity<SiteMap>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.ImageContentType).HasMaxLength(100);
        });
        builder.Entity<CameraPlacement>(e =>
        {
            e.HasOne(x => x.Map).WithMany(m => m.Placements).HasForeignKey(x => x.MapId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Camera).WithMany().HasForeignKey(x => x.CameraId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.MapId, x.CameraId }).IsUnique();
        });

        // ── ActivityHourlyCount (activity heatmap history) ───────────────────
        // Every read is "these cameras, this hour range", so cluster on (CameraId, HourUtc); the
        // all-cameras heatmap's range seek uses the HourUtc index.
        builder.Entity<ActivityHourlyCount>(e =>
        {
            e.HasKey(x => x.Id).IsClustered(false);
            e.Property(x => x.Group).HasMaxLength(100).IsRequired();
            e.Property(x => x.Label).HasMaxLength(200);
            e.HasIndex(x => new { x.CameraId, x.HourUtc }).IsClustered();
            e.HasIndex(x => x.HourUtc);
        });

        // ── TalkRecording (two-way audio) ────────────────────────────────────
        // Every read is "this camera, this time range" (playback), like MotionSpan.
        builder.Entity<TalkRecording>(e =>
        {
            e.HasOne(x => x.Camera).WithMany()
                .HasForeignKey(x => x.CameraId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.UserId).HasMaxLength(450);
            e.Property(x => x.UserName).HasMaxLength(256);
            e.Property(x => x.FilePath).HasMaxLength(1024).IsRequired();
            e.HasIndex(x => new { x.CameraId, x.StartUtc });
        });

        // ── ApiKeyPermission ─────────────────────────────────────────────────
        builder.Entity<ApiKeyPermission>(e =>
        {
            e.HasKey(x => new { x.ApiKeyId, x.Resource, x.Action });
            e.Property(x => x.Resource).HasMaxLength(64);
            e.Property(x => x.Action).HasMaxLength(64);
            e.HasOne<ApiKey>().WithMany().HasForeignKey(x => x.ApiKeyId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── UserSession ──────────────────────────────────────────────────────
        builder.Entity<UserSession>(e =>
        {
            e.Property(x => x.UserId).HasMaxLength(450).IsRequired();
            e.Property(x => x.IpAddress).HasMaxLength(64);
            e.Property(x => x.UserAgent).HasMaxLength(256);
            e.HasIndex(x => x.UserId);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── ManualRecording ──────────────────────────────────────────────────
        // Read as "who's recording now" (EndUtc null) and "this camera, this time range" (timeline).
        builder.Entity<ManualRecording>(e =>
        {
            e.HasOne(x => x.Camera).WithMany()
                .HasForeignKey(x => x.CameraId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.StartedBy).HasMaxLength(256);
            e.Property(x => x.EndedBy).HasMaxLength(256);
            e.HasIndex(x => new { x.CameraId, x.EndUtc });
        });

        // ── MotionSpan (M8) ──────────────────────────────────────────────────
        // Same clustering reasoning as Segment above — see MotionSpan's doc comment.
        builder.Entity<MotionSpan>(e =>
        {
            e.HasOne(x => x.Camera).WithMany()
                .HasForeignKey(x => x.CameraId).OnDelete(DeleteBehavior.Cascade);
            // Restrict (NO ACTION), not SetNull: SQL Server refuses to create a SetNull FK here
            // because it would be a second cascade path from Cameras down to MotionSpans (the first
            // being the direct CameraId FK above; Zones.CameraId is itself CASCADE, so deleting a
            // Camera would try to both delete these rows outright *and* null their ZoneId via Zones
            // — "may cause cycles or multiple cascade paths", confirmed against a real deploy).
            // ZoneService.DeleteAsync nulls ZoneId in application code before removing a Zone
            // instead — same end state (motion history survives, attribution is cleared), just not
            // expressed as a DB-level cascade.
            e.HasOne(x => x.Zone).WithMany()
                .HasForeignKey(x => x.ZoneId).OnDelete(DeleteBehavior.Restrict);
            // Same multi-cascade-path reasoning as Zone above, and the same application-code
            // null-out workaround — EventTagRuleService.DeleteAsync, not a DB cascade.
            e.HasOne(x => x.EventTagRule).WithMany()
                .HasForeignKey(x => x.EventTagRuleId).OnDelete(DeleteBehavior.Restrict);
            // Same multi-cascade-path reasoning as Zone/EventTagRule above — DetectedObjectCategory
            // rows are never expected to be deleted in practice (see its own doc comment), but if
            // one ever is, the span should survive with its attribution cleared rather than be
            // deleted, and SQL Server can't express that as a second SetNull path here either.
            e.HasOne(x => x.DetectedObjectCategory).WithMany()
                .HasForeignKey(x => x.DetectedObjectCategoryId).OnDelete(DeleteBehavior.Restrict);
            e.Property(x => x.DetectedObjectLabel).HasMaxLength(100);
            e.HasKey(x => x.Id).IsClustered(false);
            e.HasIndex(x => new { x.CameraId, x.StartUtc }).IsClustered();
            // Makes the check-then-insert in NodeService.RecordMotionSpansAsync race-safe for
            // AI-detection spans: two report batches racing the "does this (camera, label, start)
            // already exist" lookup can otherwise both insert, producing duplicate Snapshots cards.
            // Filtered to AI-detection rows only (DetectedObjectLabel is the discriminator) — every
            // other span source keys its identity differently and this triple isn't unique for them.
            // The columns RecordMotionSpansAsync's coalescing lookup filters on are included, so it's
            // answered inside this index; without them its plan flipped to seeking every span of the
            // camera.
            // MariaDB has no filtered indexes, and needs none here: its unique indexes already let any
            // number of rows share a NULL label.
            var aiSpanIdentity = e.HasIndex(x => new { x.CameraId, x.DetectedObjectLabel, x.StartUtc })
                .IsUnique()
                .IncludeProperties(x => new { x.EndUtc, x.ZoneId, x.EventTagRuleId, x.DetectionKind });
            if (Database.IsSqlServer()) aiSpanIdentity.HasFilter("[DetectedObjectLabel] IS NOT NULL");
            // Live's "which cameras have motion right now" polls: spans that ended in the last few seconds.
            e.HasIndex(x => x.EndUtc).IncludeProperties(x => new { x.CameraId, x.DetectionKind });
        });

        // ── DetectedObject (per-object records inside an AI-detection span) ─────
        // Cascades from its span, so span retention and camera deletion cover it. Only that one FK:
        // Camera and SpeedTrap both already cascade into MotionSpans, and SQL Server rejects a second
        // cascade path into the same table — see DetectedObject's own doc comment.
        builder.Entity<DetectedObject>(e =>
        {
            e.Property(x => x.Label).HasMaxLength(100).IsRequired();
            e.Property(x => x.PrimaryColor).HasMaxLength(20);
            e.Property(x => x.UpperColor).HasMaxLength(20);
            e.Property(x => x.LowerColor).HasMaxLength(20);
            e.HasOne(x => x.MotionSpan).WithMany(s => s.Objects)
                .HasForeignKey(x => x.MotionSpanId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.MotionSpanId, x.TrackId }).IsUnique();
            // Speed log, playback markers and the speed heatmap only ever read measured objects.
            // Filtered on SQL Server only — MariaDB has no filtered indexes and indexes every row.
            var bySpeedTime = e.HasIndex(x => new { x.CameraId, x.SpeedMeasuredAtUtc });
            var bySpeedTimeAllCameras = e.HasIndex(x => x.SpeedMeasuredAtUtc);
            if (Database.IsSqlServer())
            {
                bySpeedTime.HasFilter("[SpeedKph] IS NOT NULL");
                bySpeedTimeAllCameras.HasFilter("[SpeedKph] IS NOT NULL");
            }
        });

        // ── Faces (face detection and recognition) ──────────────────────────────
        // A Face links to its DetectedObject with ON DELETE SET NULL, not cascade, so it can outlive
        // its footage when Faces.UnknownRetentionDays asks (the retention sweep deletes the rest).
        // MotionSpan → DetectedObject → Face is then one cascade/set-null path, and Person → Face the
        // only other, so SQL Server's single-cascade-path rule holds.
        builder.Entity<Person>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.EmbeddingModel).HasMaxLength(64);
            e.Property(x => x.CreatedBy).HasMaxLength(256);
            // A name is one person (alert rules and the gallery go by person). Unnamed groups (null)
            // don't collide: SQL Server filters them out of the index, MariaDB allows many nulls. Both
            // compare names ignoring case (the databases' default collations).
            e.HasIndex(x => x.Name).IsUnique();
        });
        builder.Entity<Face>(e =>
        {
            e.Property(x => x.EmbeddingModel).HasMaxLength(64);
            e.HasOne(x => x.DetectedObject).WithMany()
                .HasForeignKey(x => x.DetectedObjectId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.Person).WithMany()
                .HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(x => x.DetectedObjectId).IsUnique();
            e.HasIndex(x => new { x.PersonId, x.AtUtc });
            e.HasIndex(x => new { x.CameraId, x.AtUtc });
            e.HasIndex(x => x.MotionSpanId);
            e.HasIndex(x => x.Clustered);
            e.HasIndex(x => x.KeepUntilUtc);
        });
        builder.Entity<PersonReferenceFace>(e =>
        {
            e.Property(x => x.EmbeddingModel).HasMaxLength(64).IsRequired();
            e.HasOne(x => x.Person).WithMany(p => p.ReferenceFaces)
                .HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.PersonId);
        });
        builder.Entity<PersonMergeRedirect>(e =>
        {
            e.HasKey(x => x.OldPersonId);
            e.HasIndex(x => x.NewPersonId);
        });
        builder.Entity<AlertRulePerson>(e =>
        {
            e.HasKey(x => new { x.AlertRuleId, x.PersonId });
            e.HasOne(x => x.AlertRule).WithMany(r => r.People)
                .HasForeignKey(x => x.AlertRuleId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Person).WithMany()
                .HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.PersonId);
        });
        builder.Entity<PersonActivityHourly>(e =>
        {
            e.HasIndex(x => new { x.CameraId, x.HourUtc, x.PersonId }).IsUnique();
            e.HasIndex(x => new { x.PersonId, x.HourUtc });
            e.HasIndex(x => x.HourUtc);
        });
        builder.Entity<PersonPath>(e =>
        {
            e.Property(x => x.Path).IsRequired();
            e.HasIndex(x => x.FaceId).IsUnique();
            e.HasIndex(x => new { x.CameraId, x.PersonId, x.AtUtc });
            e.HasIndex(x => x.PersonId);
            e.HasIndex(x => x.AtUtc);
        });
        builder.Entity<FaceHeatDirtyHour>(e =>
        {
            e.HasIndex(x => new { x.CameraId, x.HourUtc }).IsUnique();
        });

        // ── Tamper evidence ─────────────────────────────────────────────────────
        builder.Entity<SigningKey>(e =>
        {
            e.Property(x => x.Algorithm).HasMaxLength(50).IsRequired();
            e.Property(x => x.PublicKeyPem).HasMaxLength(1000).IsRequired();
            e.Property(x => x.PrivateKey).HasConversion(new StrictEncryptedStringConverter()).HasMaxLength(2000).IsRequired();
        });
        builder.Entity<SegmentChainHead>(e =>
        {
            e.HasKey(x => x.CameraId);
            e.Property(x => x.ChainHash).HasMaxLength(64).IsRequired();
        });
        builder.Entity<ChainCheckpoint>(e =>
        {
            e.Property(x => x.ChainHash).HasMaxLength(64).IsRequired();
            e.Property(x => x.Signature).HasMaxLength(200).IsRequired();
            e.HasIndex(x => new { x.CameraId, x.SegmentEndUtc });
        });
        builder.Entity<ExportManifest>(e =>
        {
            e.HasKey(x => x.ExportJobItemId);
            e.HasOne<ExportJobItem>().WithOne().HasForeignKey<ExportManifest>(x => x.ExportJobItemId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── Footage encryption ──────────────────────────────────────────────────
        builder.Entity<FootageMasterKey>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Key).HasConversion(new StrictEncryptedStringConverter()).HasMaxLength(1000).IsRequired();
        });
        builder.Entity<FootageKey>(e =>
        {
            e.Property(x => x.Wrapped).HasMaxLength(200).IsRequired();
            // One data key per camera per day; GetOrCreateDataKeyAsync relies on this to settle a race.
            e.HasIndex(x => new { x.CameraId, x.Day }).IsUnique();
        });

        // ── SpeedHourlyStat (speed heatmap history) ─────────────────────────────
        // Same shape of reads as ActivityHourlyCount: "these cameras, this hour range".
        builder.Entity<SpeedHourlyStat>(e =>
        {
            e.HasKey(x => x.Id).IsClustered(false);
            e.Property(x => x.Label).HasMaxLength(100);
            e.HasIndex(x => new { x.CameraId, x.HourUtc }).IsClustered();
            e.HasIndex(x => x.HourUtc);
        });

        // ── SceneHeatHourly (scene heatmap history) ─────────────────────────────
        // Read as "this camera, this source, this hour range"; one row per hour, source, label and
        // (motion) node run.
        builder.Entity<SceneHeatHourly>(e =>
        {
            e.HasKey(x => x.Id).IsClustered(false);
            e.Property(x => x.Label).HasMaxLength(50).IsRequired();
            e.HasIndex(x => new { x.CameraId, x.Source, x.HourUtc, x.Label, x.RunId }).IsUnique().IsClustered();
            e.HasIndex(x => x.HourUtc);
        });

        // ── CameraSceneImage (uploaded scene heatmap background) ────────────────
        builder.Entity<CameraSceneImage>(e =>
        {
            e.HasKey(x => x.CameraId);
            e.Property(x => x.ContentType).HasMaxLength(100).IsRequired();
            e.Property(x => x.UploadedBy).HasMaxLength(256);
            e.HasOne<Camera>().WithOne().HasForeignKey<CameraSceneImage>(x => x.CameraId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── SpeedTrap ───────────────────────────────────────────────────────────
        builder.Entity<SpeedTrap>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.GatesJson).HasMaxLength(1000).IsRequired();
            e.HasOne(x => x.Camera).WithMany()
                .HasForeignKey(x => x.CameraId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.CameraId);
        });

        // ── CameraEvent (M8 pass 6) ─────────────────────────────────────────────
        builder.Entity<CameraEvent>(e =>
        {
            e.HasOne(x => x.Camera).WithMany()
                .HasForeignKey(x => x.CameraId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.OnvifTopic).HasMaxLength(500).IsRequired();
            e.HasKey(x => x.Id).IsClustered(false);
            e.HasIndex(x => new { x.CameraId, x.ReceivedUtc }).IsClustered();
        });

        // ── EventTagRule (M8 pass 8) ────────────────────────────────────────────
        builder.Entity<EventTagRule>(e =>
        {
            e.HasOne(x => x.Camera).WithMany()
                .HasForeignKey(x => x.CameraId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.StartTopic).HasMaxLength(500).IsRequired();
            e.Property(x => x.StopTopic).HasMaxLength(500);
            e.Property(x => x.ColorHex).HasMaxLength(9).IsRequired(); // "#rrggbbaa" worst case
            e.HasIndex(x => new { x.CameraId, x.Name });
        });

        // ── ScheduleWindow (M8 Schedule mode) ───────────────────────────────────
        builder.Entity<ScheduleWindow>(e =>
        {
            e.HasOne(x => x.Camera).WithMany()
                .HasForeignKey(x => x.CameraId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.CameraId);
        });

        // ── DetectedObjectCategory (object detection plan decision 5) ──────────
        builder.Entity<DetectedObjectCategory>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.ColorHex).HasMaxLength(9).IsRequired(); // "#rrggbbaa" worst case, same bound EventTagRule.ColorHex uses
            e.HasIndex(x => x.Name).IsUnique();
        });

        // ── ExportJob / ExportJobItem ────────────────────────────────────────
        builder.Entity<ExportJob>(e =>
        {
            e.Property(x => x.RequestedByUserId).HasMaxLength(450).IsRequired();
            e.Property(x => x.RequestedByUserName).HasMaxLength(256);
            e.HasIndex(x => x.CreatedUtc);
        });
        builder.Entity<ExportJobItem>(e =>
        {
            // Real relationship (cascade) — an ExportJobItem has no meaning outside its parent job,
            // unlike CameraId/NodeId below which are deliberately left as plain columns.
            e.HasOne(x => x.ExportJob).WithMany(j => j.Items)
                .HasForeignKey(x => x.ExportJobId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.OutputFilePath).HasMaxLength(450);
            e.Property(x => x.OutputSha256).HasMaxLength(64);
            e.Property(x => x.ConvertedFilePath).HasMaxLength(450);
            e.Property(x => x.ConvertedSha256).HasMaxLength(64);
            e.Property(x => x.ErrorMessage).HasMaxLength(2000);
            e.HasIndex(x => new { x.ExportJobId, x.Status });
            // What ExportJobDispatcher's poll scans every cycle.
            e.HasIndex(x => x.Status);
        });

        if (Database.IsMySql())
            ConfigureForMariaDb(builder);
    }

    /// <summary>MariaDB. InnoDB caps an index key at 3072 bytes, and utf8mb4 takes 4
    /// bytes a character, so SQL Server-sized string keys don't all fit: two 450-character user/role
    /// id columns in one unique index come to 3600 bytes. Those columns only ever hold Identity's GUID
    /// strings, so 255 is plenty — the same length the provider gives Identity's own key columns.
    /// MariaDbModelTests checks every key and index against the limit.</summary>
    private static void ConfigureForMariaDb(ModelBuilder builder)
    {
        builder.HasCharSet("utf8mb4").UseCollation(MariaDbOps.Collation);

        foreach (var property in builder.Model.GetEntityTypes().SelectMany(t => t.GetDeclaredProperties()))
        {
            if (property.ClrType == typeof(string) && property.GetMaxLength() == 450
                && property.Name.EndsWith("Id", StringComparison.Ordinal))
                property.SetMaxLength(255);
        }

        builder.Entity<PushSubscription>().Property(x => x.Endpoint).HasMaxLength(MaxPushEndpointLength);
    }

    /// <summary>The longest push endpoint accepted, on either database (768 × 4 bytes is exactly
    /// MariaDB's index key limit).</summary>
    public const int MaxPushEndpointLength = 768;
}
