using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Vouch.Application.Common.Interfaces;
using Vouch.Domain.Entities;
using Vouch.Domain.Enums;

namespace Vouch.Infrastructure.Persistence;

public class ApplicationDbContext : DbContext, IApplicationDbContext
{
    internal IEncryptionService Encryption { get; }
    private readonly IEmailLookup _emailLookup;

    private readonly IRealtimeConnections? _realtime;
    private readonly TimeProvider _clock;
    public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options, IEncryptionService encryption, IEmailLookup emailLookup, IRealtimeConnections? realtime = null, TimeProvider? clock = null)
        : base(options)
    {
        Encryption = encryption;
        _emailLookup = emailLookup;
        _realtime = realtime;
        _clock = clock ?? TimeProvider.System;
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        => optionsBuilder.ReplaceService<IModelCacheKeyFactory, ProtectedModelCacheKeyFactory>();

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
        => SaveChangesAsync(acceptAllChangesOnSuccess).GetAwaiter().GetResult();

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        PrepareProtectedData();
        if (ChangeTracker.Entries<ModerationAudit>().Any(e => e.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Moderation audit entries cannot be edited through the application.");
        var revokedUsers = ChangeTracker.Entries<User>().Where(e => e.State == EntityState.Modified &&
            (e.Entity.Status is not (AccountStatus.Active or AccountStatus.InIncubation) ||
             e.Property(u => u.CampusId).IsModified || e.Property(u => u.Role).IsModified || e.Property(u => u.PasswordHash).IsModified))
            .Select(e => e.Entity.Id).ToArray();
        var campuses = ChangeTracker.Entries<User>().Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .SelectMany(e => new[] { e.Entity.CampusId, e.Property(u => u.CampusId).OriginalValue }).ToHashSet();
        var changedVouches = ChangeTracker.Entries<VouchRecord>().Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToArray();
        var voucherIds = changedVouches.SelectMany(e => new[] { e.Entity.VoucherUserId, e.Property(v => v.VoucherUserId).OriginalValue }).ToArray();
        var affectedIds = voucherIds.Concat(changedVouches.SelectMany(e => new[] { e.Entity.TargetUserId, e.Property(v => v.TargetUserId).OriginalValue }))
            .Concat(ChangeTracker.Entries<Report>().Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                .SelectMany(e => new[] { e.Entity.ReportedUserId, e.Property(r => r.ReportedUserId).OriginalValue }))
            .Concat(ChangeTracker.Entries<Block>().Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                .SelectMany(e => new[] { e.Entity.BlockerId, e.Entity.BlockedUserId })).ToArray();
        if (affectedIds.Length > 0)
            foreach (var id in await Users.Where(u => affectedIds.Contains(u.Id)).Select(u => u.CampusId).Distinct().ToListAsync(cancellationToken)) campuses.Add(id);
        if (campuses.Count == 0) return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        await using var transaction = Database.CurrentTransaction is null ? await Database.BeginTransactionAsync(cancellationToken) : null;
        // Serialize eligibility-affecting writes per campus so concurrent recalculations cannot leave an old gate value.
        foreach (var campusId in campuses.Order())
            await Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Campuses\" WHERE \"Id\" = {campusId} FOR UPDATE", cancellationToken);
        var count = await base.SaveChangesAsync(false, cancellationToken);
        if (revokedUsers.Length > 0)
        {
            var revokedAt = DateTimeOffset.UtcNow;
            await AuthSessions.Where(s => revokedUsers.Contains(s.UserId) && s.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, revokedAt), cancellationToken);
        }
        foreach (var campusId in campuses) await RecalculateCampusAsync(campusId, cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        foreach (var userId in revokedUsers) _realtime?.RevokeUser(userId);
        if (acceptAllChangesOnSuccess) ChangeTracker.AcceptAllChanges();
        return count;
    }

    // Caller must hold the campus row lock inside its transaction (including bulk lifecycle operations).
    public async Task RecalculateCampusAsync(Guid campusId, CancellationToken ct = default)
    {
        var campus = await Campuses.AsNoTracking().SingleOrDefaultAsync(c => c.Id == campusId, ct);
        if (campus is null) return;
        await TrustMetrics.RecalculateAsync(this, campusId, _clock.GetUtcNow(), ct);
        await ModerationMetrics.RecalculateAsync(this, campusId, ct);
        var readiness = await LaunchEligibility.CalculateAsync(this, campusId, campus.RequiredAmbassadorsForLaunch,
            campus.RequiredVouchesPerAmbassador, ct);
        await Campuses.Where(c => c.Id == campusId).ExecuteUpdateAsync(s => s
            .SetProperty(c => c.LaunchReadinessScore, readiness.LaunchReadinessPercentage)
            .SetProperty(c => c.IsSoftLaunchUnlocked, readiness.IsGatePassed), ct);
        var tracked = ChangeTracker.Entries<Campus>().SingleOrDefault(e => e.Entity.Id == campusId);
        if (tracked is not null)
        {
            tracked.Entity.LaunchReadinessScore = readiness.LaunchReadinessPercentage;
            tracked.Entity.IsSoftLaunchUnlocked = readiness.IsGatePassed;
        }
    }

    private void PrepareProtectedData()
    {
        foreach (var entry in ChangeTracker.Entries().Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            if (entry.Entity is User user)
            {
                user.Email = _emailLookup.Normalize(user.Email);
                user.EmailLookupHash = _emailLookup.Hash(user.Email);
            }
            if (entry.Entity is AmbassadorInvite invite)
            {
                if (invite.IntendedEmail is not null) invite.IntendedEmail = _emailLookup.Normalize(invite.IntendedEmail);
                invite.IntendedEmailLookupHash = invite.IntendedEmail is null ? null : _emailLookup.Hash(invite.IntendedEmail);
            }
            foreach (var column in ProtectedColumns.Strings.Where(c => c.Limit > 0 && c.Table == entry.Metadata.GetTableName()))
                if (entry.Property(column.Column).CurrentValue is string value && value.Length > column.Limit)
                    throw new ArgumentException($"{column.Purpose} must not exceed {column.Limit} characters.");
        }
    }

    public DbSet<Campus> Campuses => Set<Campus>();
    public DbSet<User> Users => Set<User>();
    public DbSet<AuthSession> AuthSessions => Set<AuthSession>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<AmbassadorInvite> AmbassadorInvites => Set<AmbassadorInvite>();
    public DbSet<EmailVerification> EmailVerifications => Set<EmailVerification>();
    public DbSet<VouchRecord> Vouches => Set<VouchRecord>();
    public DbSet<PeerVouchRequest> VouchRequests => Set<PeerVouchRequest>();
    public DbSet<DailyMatch> Matches => Set<DailyMatch>();
    public DbSet<DailyReflection> Reflections => Set<DailyReflection>();
    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<Report> Reports => Set<Report>();
    public DbSet<ModerationAudit> ModerationAudits => Set<ModerationAudit>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<PhotoAsset> PhotoAssets => Set<PhotoAsset>();
    public DbSet<AccountDeletion> AccountDeletions => Set<AccountDeletion>();
    public DbSet<NotificationReceipt> NotificationReceipts => Set<NotificationReceipt>();
    public DbSet<Block> Blocks => Set<Block>();
    public DbSet<IcebreakerPrompt> Icebreakers => Set<IcebreakerPrompt>();
    public DbSet<ProtectionState> ProtectionStates => Set<ProtectionState>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<AccountDeletion>(b =>
        {
            b.HasOne<Campus>().WithMany().HasForeignKey(d => d.CampusId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<User>().WithMany().HasForeignKey(d => d.UserId).OnDelete(DeleteBehavior.SetNull);
            b.HasIndex(d => d.UserId).IsUnique();
            b.HasIndex(d => new { d.NextAttemptAt, d.LeaseUntil }).HasFilter("\"CompletedAt\" IS NULL");
            b.HasIndex(d => new { d.CampusId, d.RequestedAt });
            b.Property(d => d.LastErrorCode).HasMaxLength(40);
            b.Property(d => d.PolicyVersion).HasMaxLength(32);
        });
        modelBuilder.Entity<AuthSession>(b =>
        {
            b.HasOne(s => s.User).WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(s => new { s.UserId, s.RevokedAt });
        });
        modelBuilder.Entity<RefreshToken>(b =>
        {
            b.Property(t => t.TokenHash).HasMaxLength(64).IsRequired();
            b.HasIndex(t => t.TokenHash).IsUnique();
            b.HasOne(t => t.Session).WithMany().HasForeignKey(t => t.SessionId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<ProtectionState>(builder =>
        {
            builder.HasKey(s => s.Id);
            builder.Property(s => s.LookupKeyCheck).HasMaxLength(64);
            builder.Property(s => s.EncryptionCheck).HasColumnType("text");
        });

        // Value Comparers for Collections
        var stringListComparer = new ValueComparer<List<string>>(
            (c1, c2) => c1 != null && c2 != null && c1.SequenceEqual(c2),
            c => c.Aggregate(0, (a, v) => HashCode.Combine(a, v.GetHashCode())),
            c => c.ToList());

        var interestsComparer = new ValueComparer<List<IntellectualInterest>>(
            (c1, c2) => c1 != null && c2 != null && c1.SequenceEqual(c2),
            c => c.Aggregate(0, (a, v) => HashCode.Combine(a, v.GetHashCode())),
            c => c.ToList());

        // Campus Configuration
        modelBuilder.Entity<Campus>(builder =>
        {
            builder.HasKey(c => c.Id);
            builder.HasIndex(c => c.Code).IsUnique();
            builder.Property(c => c.Name).HasMaxLength(150);
            builder.Property(c => c.Code).HasMaxLength(20);
            builder.Property(c => c.DomainPattern).HasMaxLength(100);
        });

        // User Configuration
        modelBuilder.Entity<User>(builder =>
        {
            builder.HasKey(u => u.Id);
            builder.HasIndex(u => u.EmailLookupHash).IsUnique();
            builder.Property(u => u.EmailLookupHash).HasMaxLength(64).IsRequired();
            builder.HasIndex(u => new { u.CampusId, u.Status });

            builder.Property(u => u.Email).HasMaxLength(120);
            builder.Property(u => u.FullName).HasMaxLength(120);
            builder.Property(u => u.Bio).HasMaxLength(280);
            builder.Property(u => u.Faculty).HasMaxLength(100);
            builder.Property(u => u.Department).HasMaxLength(100);

            builder.Property(u => u.DeepValues)
                .HasConversion(
                    v => Encryption.Encrypt(JsonSerializer.Serialize(v, (JsonSerializerOptions?)null), "Users.DeepValues"),
                    v => JsonSerializer.Deserialize<List<string>>(Encryption.Decrypt(v, "Users.DeepValues"), (JsonSerializerOptions?)null) ?? new List<string>())
                .Metadata.SetValueComparer(stringListComparer);

            builder.Property(u => u.IntellectualInterests)
                .HasConversion(
                    v => Encryption.Encrypt(JsonSerializer.Serialize(v, (JsonSerializerOptions?)null), "Users.IntellectualInterests"),
                    v => JsonSerializer.Deserialize<List<IntellectualInterest>>(Encryption.Decrypt(v, "Users.IntellectualInterests"), (JsonSerializerOptions?)null) ?? new List<IntellectualInterest>())
                .Metadata.SetValueComparer(interestsComparer);

            builder.HasOne(u => u.Campus)
                .WithMany(c => c.Users)
                .HasForeignKey(u => u.CampusId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // VouchRecord Configuration (REQ-6: Unique pair Voucher -> Target)
        modelBuilder.Entity<PeerVouchRequest>(b =>
        {
            b.HasOne(r => r.Requester).WithMany().HasForeignKey(r => r.RequesterId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne(r => r.RequestedVoucher).WithMany().HasForeignKey(r => r.RequestedVoucherId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(r => new { r.RequesterId, r.RequestedVoucherId }).IsUnique().HasFilter("\"Status\" = 1");
            b.HasIndex(r => new { r.RequesterId, r.CreatedAt });
            b.HasIndex(r => new { r.RequestedVoucherId, r.CreatedAt });
        });
        modelBuilder.Entity<VouchRecord>(builder =>
        {
            builder.HasKey(v => v.Id);
            builder.HasIndex(v => new { v.TargetUserId, v.VoucherUserId }).IsUnique();

            builder.HasOne(v => v.TargetUser)
                .WithMany(u => u.VouchesReceived)
                .HasForeignKey(v => v.TargetUserId)
                .OnDelete(DeleteBehavior.Restrict);

            builder.HasOne(v => v.VoucherUser)
                .WithMany(u => u.VouchesGiven)
                .HasForeignKey(v => v.VoucherUserId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // DailyMatch Configuration
        modelBuilder.Entity<DailyMatch>(builder =>
        {
            builder.HasKey(m => m.Id);
            builder.HasIndex(m => new { m.CampusId, m.CycleDate });
            builder.HasIndex(m => new { m.UserAId, m.CycleDate });
            builder.HasIndex(m => new { m.UserBId, m.CycleDate });
            builder.HasIndex(m => m.ResultingConversationId).IsUnique();

            builder.HasOne(m => m.UserA)
                .WithMany()
                .HasForeignKey(m => m.UserAId)
                .OnDelete(DeleteBehavior.Restrict);

            builder.HasOne(m => m.UserB)
                .WithMany()
                .HasForeignKey(m => m.UserBId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // Conversation Configuration
        modelBuilder.Entity<Conversation>(builder =>
        {
            builder.HasKey(c => c.Id);
            builder.HasOne<DailyMatch>()
                .WithOne()
                .HasForeignKey<Conversation>(c => c.SourceMatchId)
                .OnDelete(DeleteBehavior.SetNull);

            builder.HasOne(c => c.UserA)
                .WithMany()
                .HasForeignKey(c => c.UserAId)
                .OnDelete(DeleteBehavior.Restrict);

            builder.HasOne(c => c.UserB)
                .WithMany()
                .HasForeignKey(c => c.UserBId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // Message Configuration
        modelBuilder.Entity<Message>(builder =>
        {
            builder.HasKey(m => m.Id);
            builder.HasIndex(m => new { m.ConversationId, m.SentAt });

            // Step 19: Body max length matches FluentValidation rule (2000 chars)
            builder.Property(m => m.Body).HasMaxLength(2000).IsRequired();

            // Step 19: MessageType stored as int column; entity default = Text (1)
            builder.Property(m => m.Type).HasColumnName("Type");

            builder.HasOne(m => m.Conversation)
                .WithMany(c => c.Messages)
                .HasForeignKey(m => m.ConversationId)
                .OnDelete(DeleteBehavior.Cascade);

            builder.HasOne(m => m.Sender)
                .WithMany()
                .HasForeignKey(m => m.SenderId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // Report Configuration
        modelBuilder.Entity<PhotoAsset>(b =>
        {
            b.HasOne(p => p.Owner).WithOne().HasForeignKey<PhotoAsset>(p => p.OwnerId).OnDelete(DeleteBehavior.Cascade);
            b.Property(p => p.ProcessingVersion).HasMaxLength(32);
        });
        modelBuilder.Entity<Notification>(b =>
        {
            b.HasOne<Campus>().WithMany().HasForeignKey(n => n.CampusId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<User>().WithMany().HasForeignKey(n => n.RecipientUserId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne(n => n.SubjectUser).WithMany().HasForeignKey(n => n.SubjectUserId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne(n => n.Conversation).WithMany().HasForeignKey(n => n.ConversationId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne(n => n.Report).WithMany().HasForeignKey(n => n.ReportId).OnDelete(DeleteBehavior.Cascade);
            b.Property(n => n.DedupeKey).HasMaxLength(180);
            b.Property(n => n.LastErrorCode).HasMaxLength(40);
            b.HasIndex(n => n.DedupeKey).IsUnique();
            b.HasIndex(n => new { n.CampusId, n.RecipientUserId, n.CreatedAt });
            b.HasIndex(n => new { n.NextAttemptAt, n.LeaseUntil }).HasFilter("\"CompletedAt\" IS NULL AND \"CancelledAt\" IS NULL");
        });
        modelBuilder.Entity<NotificationReceipt>(b =>
        {
            b.HasKey(r => new { r.NotificationId, r.UserId });
            b.HasOne(r => r.Notification).WithMany().HasForeignKey(r => r.NotificationId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<User>().WithMany().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<ModerationAudit>(b =>
        {
            b.HasOne(a => a.SubjectUser).WithMany().HasForeignKey(a => a.SubjectUserId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne(a => a.Report).WithMany().HasForeignKey(a => a.ReportId).OnDelete(DeleteBehavior.SetNull);
            b.HasIndex(a => new { a.CampusId, a.SubjectUserId, a.CreatedAt });
        });
        modelBuilder.Entity<Report>(builder =>
        {
            builder.HasKey(r => r.Id);
            builder.HasIndex(r => new { r.ReportedUserId, r.Status });

            builder.HasOne(r => r.Reporter)
                .WithMany(u => u.ReportsSubmitted)
                .HasForeignKey(r => r.ReporterId)
                .OnDelete(DeleteBehavior.Restrict);

            builder.HasOne(r => r.ReportedUser)
                .WithMany(u => u.ReportsAgainst)
                .HasForeignKey(r => r.ReportedUserId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // Block Configuration
        modelBuilder.Entity<Block>(builder =>
        {
            builder.HasKey(b => new { b.BlockerId, b.BlockedUserId });

            builder.HasOne(b => b.Blocker)
                .WithMany(u => u.BlockedUsers)
                .HasForeignKey(b => b.BlockerId)
                .OnDelete(DeleteBehavior.Cascade);

            builder.HasOne(b => b.BlockedUser)
                .WithMany(u => u.BlockedByUsers)
                .HasForeignKey(b => b.BlockedUserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // IcebreakerPrompt Configuration
        modelBuilder.Entity<IcebreakerPrompt>(builder =>
        {
            builder.HasKey(i => i.Id);
            builder.Property(i => i.PromptText).HasMaxLength(500);
            builder.Property(i => i.Tags)
                .HasConversion(
                    v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                    v => JsonSerializer.Deserialize<List<string>>(v, (JsonSerializerOptions?)null) ?? new List<string>())
                .Metadata.SetValueComparer(stringListComparer);
        });

        // DailyReflection Configuration
        modelBuilder.Entity<DailyReflection>(builder =>
        {
            builder.HasKey(r => r.Id);
            builder.Property(r => r.Quote).HasMaxLength(500);
            builder.Property(r => r.Author).HasMaxLength(150);
            builder.Property(r => r.ThoughtProvokingQuestion).HasMaxLength(500);
        });

        // AmbassadorInvite Configuration (REQ-A1, Step 8)
        modelBuilder.Entity<AmbassadorInvite>(builder =>
        {
            builder.HasKey(i => i.Id);
            builder.HasIndex(i => i.TokenHash).IsUnique();
            builder.Property(i => i.TokenHash).HasMaxLength(64).IsRequired();
            builder.Property(i => i.IntendedEmail).HasMaxLength(120);
            builder.Property(i => i.IntendedEmailLookupHash).HasMaxLength(64);

            builder.HasOne(i => i.Campus)
                .WithMany()
                .HasForeignKey(i => i.CampusId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<EmailVerification>(builder =>
        {
            builder.HasKey(v => v.Id);
            builder.HasIndex(v => v.TokenHash).IsUnique();
            builder.HasIndex(v => v.UserId).IsUnique(); // one current challenge per user
            builder.Property(v => v.TokenHash).HasMaxLength(64).IsRequired();
            builder.Property(v => v.EmailLookupHash).HasMaxLength(64).IsRequired();
            builder.HasOne(v => v.User).WithMany().HasForeignKey(v => v.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        foreach (var column in ProtectedColumns.Strings)
        {
            var entity = modelBuilder.Model.GetEntityTypes().Single(e => e.GetTableName() == column.Table);
            var property = modelBuilder.Entity(entity.ClrType).Property(column.Column).HasColumnType("text")
                .HasConversion(new ValueConverter<string, string>(
                    value => Encryption.Encrypt(value, column.Purpose), value => Encryption.Decrypt(value, column.Purpose)));
            property.Metadata.SetMaxLength(null);
        }
    }
}
