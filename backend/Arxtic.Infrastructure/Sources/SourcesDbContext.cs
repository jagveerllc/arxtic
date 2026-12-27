using System.Text.Json;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Arxtic.Infrastructure.Sources;

public class SourcesDbContext : DbContext
{
    public SourcesDbContext(DbContextOptions<SourcesDbContext> options) : base(options) { }

    /// <summary><c>items</c> as <c>[{key, title, url, publishedAt, text}]</c>.</summary>
    private static readonly JsonSerializerOptions ItemsJson = new(JsonSerializerDefaults.Web);

    public DbSet<Source> Sources => Set<Source>();
    public DbSet<OutsideAccount> OutsideAccounts => Set<OutsideAccount>();
    public DbSet<SourceSnapshot> SourceSnapshots => Set<SourceSnapshot>();
    public DbSet<SourceHook> SourceHooks => Set<SourceHook>();
    public DbSet<HookDelivery> HookDeliveries => Set<HookDelivery>();
    public DbSet<InboundMessage> InboundMessages => Set<InboundMessage>();
    public DbSet<InboundAddress> InboundAddresses => Set<InboundAddress>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Source>(builder =>
        {
            builder.ToTable("Sources");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).ValueGeneratedNever();
            builder.Property(x => x.ProjectId).IsRequired();
            builder.Property(x => x.ConnectorType).HasConversion<string>().HasMaxLength(20).IsRequired();
            builder.Property(x => x.Name).HasMaxLength(200).IsRequired();
            builder.Property(x => x.ConnectionConfig).HasColumnType("text");
            builder.Property(x => x.HealthStatus).HasConversion<string>().HasMaxLength(20).IsRequired();
            builder.Property(x => x.LastFetchedAtUtc);
            builder.Property(x => x.LastReadAtUtc);
            builder.Property(x => x.ReadOpenly);
            builder.Property(x => x.LastError).HasMaxLength(Source.MaxErrorLength);
            builder.Property(x => x.FailedChecks);
            builder.Ignore(x => x.IsUnreadable);
            builder.Property(x => x.CreatedAtUtc).IsRequired();
            builder.Property(x => x.UpdatedAtUtc).IsRequired();
            builder.Property(x => x.CheckInterval).HasConversion<string>().HasMaxLength(20).IsRequired();
            builder.Property(x => x.NextCheckAt);
            builder.Property(x => x.LastChangedAt);
            builder.Property(x => x.HookPendingAt);

            builder.HasIndex(x => x.ProjectId);
            builder.HasIndex(x => x.NextCheckAt);
        });

        modelBuilder.Entity<SourceSnapshot>(builder =>
        {
            builder.ToTable("source_snapshots");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(x => x.SourceId).HasColumnName("source_id").IsRequired();
            builder.Property(x => x.FetchedAtUtc).HasColumnName("fetched_at").IsRequired();
            builder.Property(x => x.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(20).IsRequired();
            builder.Property(x => x.Text).HasColumnName("text").HasColumnType("text");
            builder.Property(x => x.ContentHash).HasColumnName("content_hash").HasMaxLength(64);
            builder.Property(x => x.DiffFromPrevious).HasColumnName("diff_from_previous").HasColumnType("text");
            builder.Property(x => x.ItemKeys)
                .HasColumnName("item_keys")
                .HasColumnType("jsonb")
                .IsRequired()
                .HasConversion(
                    keys => JsonSerializer.Serialize(keys, (JsonSerializerOptions?)null),
                    json => JsonSerializer.Deserialize<List<string>>(json, (JsonSerializerOptions?)null) ?? new List<string>(),
                    new ValueComparer<IReadOnlyList<string>>(
                        (a, b) => a!.SequenceEqual(b!),
                        keys => keys.Aggregate(0, (hash, key) => HashCode.Combine(hash, key.GetHashCode())),
                        keys => keys.ToList()));
            builder.Property(x => x.Items)
                .HasColumnName("items")
                .HasColumnType("jsonb")
                .IsRequired()
                .HasConversion(
                    items => JsonSerializer.Serialize(items, ItemsJson),
                    json => JsonSerializer.Deserialize<List<SourceSnapshotItem>>(json, ItemsJson) ?? new List<SourceSnapshotItem>(),
                    new ValueComparer<IReadOnlyList<SourceSnapshotItem>>(
                        (a, b) => a!.SequenceEqual(b!),
                        items => items.Aggregate(0, (hash, item) => HashCode.Combine(hash, item.GetHashCode())),
                        items => items.ToList()));
            builder.Property(x => x.ETag).HasColumnName("etag").HasMaxLength(SourceSnapshot.MaxValidatorChars);
            builder.Property(x => x.LastModified).HasColumnName("last_modified").HasMaxLength(SourceSnapshot.MaxValidatorChars);
            builder.Property(x => x.Error).HasColumnName("error").HasMaxLength(SourceSnapshot.MaxErrorChars);

            builder.HasIndex(x => new { x.SourceId, x.FetchedAtUtc });
            // Deleting a source deletes its snapshots in the same statement.
            builder.HasOne<Source>().WithMany().HasForeignKey(x => x.SourceId).OnDelete(DeleteBehavior.Cascade);
        });

        // Accounts at other services (CONTRACTS C33.1), owned by a project, which has at most one per service, except
        // Google's: one for each person who picked files.
        modelBuilder.AddOutsideAccountTable();
        modelBuilder.Entity<OutsideAccount>().HasIndex(x => new { x.OwnerId, x.Provider }).IsUnique().HasFilter("\"Provider\" <> 'google'");

        // CONTRACTS C34.1, C40.4.
        modelBuilder.Entity<SourceHook>(builder =>
        {
            builder.ToTable("source_hooks");
            builder.HasKey(x => x.SourceId);
            builder.Property(x => x.SourceId).HasColumnName("source_id").ValueGeneratedNever();
            builder.Property(x => x.HookId).HasColumnName("hook_id").HasMaxLength(SourceHook.HookIdChars).IsRequired();
            builder.Property(x => x.Mode).HasColumnName("mode").HasConversion<string>().HasMaxLength(20).IsRequired();
            builder.Property(x => x.SecretCiphertext).HasColumnName("secret_ciphertext").HasColumnType("text").IsRequired();
            builder.Property(x => x.Enabled).HasColumnName("enabled").IsRequired();
            builder.Property(x => x.CreatedByUserId).HasColumnName("created_by_user_id");
            builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
            builder.Property(x => x.RotatedAt).HasColumnName("rotated_at").IsRequired();
            builder.Property(x => x.LastReceivedAt).HasColumnName("last_received_at");
            builder.Property(x => x.LastAcceptedAt).HasColumnName("last_accepted_at");

            builder.HasIndex(x => x.HookId).IsUnique();
            builder.HasOne<Source>().WithOne().HasForeignKey<SourceHook>(x => x.SourceId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<HookDelivery>(builder =>
        {
            builder.ToTable("hook_deliveries");
            builder.HasKey(x => new { x.Provider, x.DeliveryKey });
            builder.Property(x => x.Provider).HasColumnName("provider").HasMaxLength(HookDelivery.MaxProviderChars);
            builder.Property(x => x.DeliveryKey).HasColumnName("delivery_key").HasMaxLength(HookDelivery.MaxDeliveryKeyChars);
            builder.Property(x => x.ReceivedAt).HasColumnName("received_at").IsRequired();

            // HookDeliveryPruneSweep deletes by age.
            builder.HasIndex(x => x.ReceivedAt);
        });

        modelBuilder.Entity<InboundMessage>(builder =>
        {
            builder.ToTable("inbound_messages");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(x => x.SourceId).HasColumnName("source_id").IsRequired();
            builder.Property(x => x.ReceivedAt).HasColumnName("received_at").IsRequired();
            builder.Property(x => x.MessageIdHash).HasColumnName("message_id_hash").HasMaxLength(64).IsRequired();
            builder.Property(x => x.SenderName).HasColumnName("sender_name").HasMaxLength(InboundMessage.MaxSenderNameChars);
            builder.Property(x => x.Subject).HasColumnName("subject").HasMaxLength(InboundMessage.MaxSubjectChars).IsRequired();
            builder.Property(x => x.SentAt).HasColumnName("sent_at");
            builder.Property(x => x.BodyMarkdown).HasColumnName("body_markdown").HasColumnType("text").IsRequired();
            builder.Property(x => x.RawBytes).HasColumnName("raw_bytes").IsRequired();
            builder.Property(x => x.Attachments)
                .HasColumnName("attachments")
                .HasColumnType("jsonb")
                .IsRequired()
                .HasConversion(
                    attachments => JsonSerializer.Serialize(attachments, ItemsJson),
                    json => JsonSerializer.Deserialize<List<InboundAttachment>>(json, ItemsJson) ?? new List<InboundAttachment>(),
                    new ValueComparer<IReadOnlyList<InboundAttachment>>(
                        (a, b) => a!.SequenceEqual(b!),
                        attachments => attachments.Aggregate(0, (hash, a) => HashCode.Combine(hash, a.GetHashCode())),
                        attachments => attachments.ToList()));

            builder.HasIndex(x => new { x.SourceId, x.MessageIdHash }).IsUnique();
            builder.HasIndex(x => new { x.SourceId, x.ReceivedAt });
            builder.HasOne<Source>().WithMany().HasForeignKey(x => x.SourceId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<InboundAddress>(builder =>
        {
            builder.ToTable("inbound_addresses");
            builder.HasKey(x => x.SourceId);
            builder.Property(x => x.SourceId).HasColumnName("source_id").ValueGeneratedNever();
            builder.Property(x => x.TokenHash).HasColumnName("token_hash").HasMaxLength(64).IsRequired();
            builder.Property(x => x.TokenCiphertext).HasColumnName("token_ciphertext").HasColumnType("text").IsRequired();
            builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
            builder.Property(x => x.RotatedAt).HasColumnName("rotated_at").IsRequired();

            builder.HasIndex(x => x.TokenHash).IsUnique();
            builder.HasOne<Source>().WithOne().HasForeignKey<InboundAddress>(x => x.SourceId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
