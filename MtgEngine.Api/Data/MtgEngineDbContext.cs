using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Data;

public sealed class MtgEngineDbContext : DbContext
{
    public DbSet<AccountSession> AccountSessions => Set<AccountSession>();
    public DbSet<AccountCode> AccountCodes => Set<AccountCode>();
    public DbSet<User> Users => Set<User>();
    public DbSet<UserAvatar> UserAvatars => Set<UserAvatar>();
    public DbSet<CollectionUndo> CollectionUndos => Set<CollectionUndo>();
    public DbSet<DeckFolder> DeckFolders => Set<DeckFolder>();
    public DbSet<DeckHistoryEntry> DeckHistory => Set<DeckHistoryEntry>();
    public DbSet<DeckArrangement> DeckArrangements => Set<DeckArrangement>();
    public DbSet<DeckCategory> DeckCategories => Set<DeckCategory>();
    public DbSet<Collection> Collections => Set<Collection>();
    public DbSet<CollectionCard> CollectionCards => Set<CollectionCard>();
    public DbSet<StorageLocation> StorageLocations => Set<StorageLocation>();
    public DbSet<CardSynergyScore> CardSynergyScores => Set<CardSynergyScore>();
    public DbSet<AiResponseCache> AiResponseCache => Set<AiResponseCache>();
    public DbSet<ForumPost> ForumPosts => Set<ForumPost>();
    public DbSet<ForumComment> ForumComments => Set<ForumComment>();
    public DbSet<CardPriceSnapshot> CardPriceSnapshots => Set<CardPriceSnapshot>();
    public DbSet<CollectionValueSnapshot> CollectionValueSnapshots => Set<CollectionValueSnapshot>();
    public DbSet<CollectionCardEvent> CollectionCardEvents => Set<CollectionCardEvent>();
    public DbSet<LifeMatch> LifeMatches => Set<LifeMatch>();
    public DbSet<LifeMatchSeat> LifeMatchSeats => Set<LifeMatchSeat>();
    public DbSet<LifeSeatToken> LifeSeatTokens => Set<LifeSeatToken>();
    public DbSet<ContentReport> ContentReports => Set<ContentReport>();
    public DbSet<HiddenContent> HiddenContents => Set<HiddenContent>();
    public DbSet<UserBlock> UserBlocks => Set<UserBlock>();
    public DbSet<ModerationAction> ModerationActions => Set<ModerationAction>();

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        DiscardHistory(staleOnly: true);
        try
        {
            var changes = Data.DeckHistory.Tracked(this);
            await using var tx = changes.Length > 0 && Database.CurrentTransaction is null
                ? await Database.BeginTransactionAsync(cancellationToken) : null;
            foreach (var change in changes)
                await Data.DeckHistory.CaptureAsync(this, change, cancellationToken);
            var saved = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
            if (tx is not null)
                await tx.CommitAsync(cancellationToken);
            return saved;
        }
        finally
        {
            // Never kept tracked: a retry must snapshot again, and a rollback frees the id for reuse.
            DiscardHistory(staleOnly: false);
        }
    }

    // Stale: staged under a transaction that has since ended, so its write failed.
    internal void DiscardHistory(bool staleOnly)
    {
        if (!staleOnly || HistoryStagedIn != Database.CurrentTransaction?.TransactionId)
            foreach (var entry in ChangeTracker.Entries<DeckHistoryEntry>().ToArray())
                entry.State = EntityState.Detached;
    }

    internal Guid? HistoryStagedIn { get; set; }

    internal TimeProvider Clock { get; }

    public MtgEngineDbContext(DbContextOptions<MtgEngineDbContext> options, TimeProvider? clock = null)
        : base(options)
    {
        Clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// Every <see cref="DateTime"/> in this database is UTC, and is read back saying so.
    /// </summary>
    /// <remarks>
    /// SQLite has no date type: values round-trip through TEXT and materialize as
    /// <see cref="DateTimeKind.Unspecified"/>. System.Text.Json then serializes them with no
    /// trailing <c>Z</c>, and JavaScript reads a bare date-time as *local* — so for a browser at
    /// UTC-5 every timestamp arrived five hours in the future. That is what made the card
    /// modal's History tab read "just now" for five hours, and it applied equally to
    /// <c>addedAt</c>, forum post times and everything else on the wire.
    /// <para>
    /// Applied as a convention rather than per property so a new entity cannot quietly opt out
    /// of it. Writing normalizes a Local value instead of trusting it, because storing local
    /// wall-clock and then labelling it UTC on read would bake in the very error this removes.
    /// </para>
    /// </remarks>
    protected override void ConfigureConventions(ModelConfigurationBuilder builder)
    {
        base.ConfigureConventions(builder);
        builder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
        builder.Properties<DateTime?>().HaveConversion<NullableUtcDateTimeConverter>();
    }

    private sealed class UtcDateTimeConverter : ValueConverter<DateTime, DateTime>
    {
        public UtcDateTimeConverter()
            : base(
                v => v.Kind == DateTimeKind.Local ? v.ToUniversalTime() : v,
                v => DateTime.SpecifyKind(v, DateTimeKind.Utc))
        {
        }
    }

    private sealed class NullableUtcDateTimeConverter : ValueConverter<DateTime?, DateTime?>
    {
        public NullableUtcDateTimeConverter()
            : base(
                v => v.HasValue && v.Value.Kind == DateTimeKind.Local ? v.Value.ToUniversalTime() : v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v)
        {
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);


        modelBuilder.Entity<AccountSession>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.RefreshHash).IsUnique();
            e.HasIndex(x => new { x.UserId, x.FamilyId });
            e.Property(x => x.RefreshHash).HasMaxLength(64);
            e.Property(x => x.DeviceLabel).HasMaxLength(160);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<AccountCode>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.UserId, x.Purpose });
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<User>().HasQueryFilter(u => u.DeletedAt == null);
        modelBuilder.Entity<CollectionUndo>().HasIndex(u => new { u.UserId, u.ExpiresAt });
        // A deleted collection or deck is hidden, not removed, until DeletedCollectionPurge runs
        // (issue #27). Its cards, its forum post and that post's comments are hidden with it, so
        // no read anywhere can see them. Undo, the purge and account deletion opt out with
        // IgnoreQueryFilters. A post or comment a moderator hid (HiddenAt, MtgEngine#139) drops
        // out the same way, and a hidden post takes its comments with it.
        modelBuilder.Entity<Collection>().HasQueryFilter(c => c.DeletedAt == null);
        modelBuilder.Entity<CollectionCard>().HasQueryFilter(c => c.Collection.DeletedAt == null);
        modelBuilder.Entity<ForumPost>().HasQueryFilter(p => p.HiddenAt == null && Collections.Any(c => c.Id == p.DeckId));
        modelBuilder.Entity<ForumComment>().HasQueryFilter(c => c.HiddenAt == null && ForumPosts.Any(p => p.Id == c.ForumPostId));
        modelBuilder.Entity<CollectionValueSnapshot>().HasQueryFilter(s => Collections.Any(c => c.Id == s.CollectionId));
        modelBuilder.Entity<Collection>().HasIndex(c => c.DeletedAt);
        // User
        modelBuilder.Entity<User>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Username).IsRequired().HasMaxLength(64).UseCollation("NOCASE");
            entity.Property(e => e.Email).IsRequired().HasMaxLength(256).UseCollation("NOCASE");
            entity.Property(e => e.PasswordHash).IsRequired();
            entity.Property(e => e.CreatedAt).IsRequired();
            entity.Property(e => e.PreferencesJson).HasColumnType("TEXT");
            entity.HasIndex(e => e.Username).IsUnique();
            entity.HasIndex(e => e.Email).IsUnique();

            // Profile text. These lengths are the same numbers the request DTO validates
            // with -- SQLite does not enforce HasMaxLength, so the DataAnnotations on
            // UpdateProfileRequest are what actually stops an oversized value; keeping the
            // two in step means a future move off SQLite does not start rejecting rows the
            // API accepts.
            entity.Property(e => e.DisplayName).HasMaxLength(64);
            entity.Property(e => e.Tagline).HasMaxLength(120);
            entity.Property(e => e.Bio).HasMaxLength(2000);
            entity.Property(e => e.FavoriteFormat).HasMaxLength(32);
            entity.Property(e => e.FavoriteCommanderOracleId).HasMaxLength(64);
        });

        // UserAvatar -- one row per user, holding the image bytes.
        modelBuilder.Entity<UserAvatar>(entity =>
        {
            entity.HasKey(e => e.UserId);
            entity.Property(e => e.ContentType).IsRequired().HasMaxLength(64);
            entity.Property(e => e.Data).IsRequired();
            entity.Property(e => e.ETag).IsRequired().HasMaxLength(64);
            entity.Property(e => e.UpdatedAt).IsRequired();

            // Cascade: an avatar is meaningless without its user, and leaving orphaned
            // blobs behind would keep a deleted account's picture reachable by id.
            entity.HasOne<User>()
                .WithOne()
                .HasForeignKey<UserAvatar>(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DeckHistoryEntry>(entity =>
        {
            entity.HasOne<Collection>().WithMany().HasForeignKey(e => e.DeckId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(e => new { e.DeckId, e.Id });
            entity.Property(e => e.Kind).HasConversion<string>().HasMaxLength(16);
            entity.Property(e => e.OracleId).HasMaxLength(128);
            entity.Property(e => e.CardName).HasMaxLength(200);
            entity.Property(e => e.From).HasMaxLength(200);
            entity.Property(e => e.To).HasMaxLength(200);
        });

        modelBuilder.Entity<DeckArrangement>(entity =>
        {
            entity.HasKey(a => a.DeckId);
            entity.HasQueryFilter(a => Collections.Any(d => d.Id == a.DeckId));
            entity.HasOne<Collection>().WithOne().HasForeignKey<DeckArrangement>(a => a.DeckId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DeckCategory>(entity =>
        {
            entity.HasQueryFilter(c => Collections.Any(d => d.Id == c.DeckId));
            entity.HasOne<Collection>().WithMany(d => d.Categories).HasForeignKey(c => c.DeckId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(c => c.Name).HasMaxLength(DeckCategory.NameLimit);
            entity.Property(c => c.NameKey).HasMaxLength(DeckCategory.NameLimit);
            entity.HasIndex(c => new { c.DeckId, c.NameKey }).IsUnique();
        });

        modelBuilder.Entity<DeckFolder>(entity =>
        {
            entity.Property(f => f.UserId).HasMaxLength(256);
            entity.Property(f => f.Name).HasMaxLength(DeckFolder.NameLimit);
            entity.Property(f => f.NameKey).HasMaxLength(DeckFolder.NameLimit);
            entity.HasIndex(f => new { f.UserId, f.NameKey }).IsUnique();
        });

        // Collection
        modelBuilder.Entity<Collection>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.UserId).IsRequired().HasMaxLength(256);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(256);
            entity.Property(e => e.Description).HasMaxLength(1000);
            entity.Property(e => e.IsDeck).IsRequired().HasDefaultValue(false);
            entity.Property(e => e.Kind).IsRequired().HasMaxLength(16).HasDefaultValue(CollectionKinds.Collection);
            entity.Property(e => e.Tags)
                .HasColumnType("TEXT")
                .HasConversion(
                    v => System.Text.Json.JsonSerializer.Serialize(v, (System.Text.Json.JsonSerializerOptions?)null),
                    v => string.IsNullOrEmpty(v)
                        ? new List<string>()
                        : System.Text.Json.JsonSerializer.Deserialize<List<string>>(v, (System.Text.Json.JsonSerializerOptions?)null) ?? new List<string>()
                )
                .Metadata.SetValueComparer(new ValueComparer<List<string>>(
                    (left, right) => left == right || (left != null && right != null && left.SequenceEqual(right)),
                    values => values.Aggregate(0, (hash, value) => HashCode.Combine(hash, value)),
                    values => values.ToList()));
            entity.Property(e => e.CreatedAt).IsRequired();
            entity.Property(e => e.UpdatedAt).IsRequired();

            // Relationships
            entity.HasOne(d => d.Folder).WithMany().HasForeignKey(d => d.FolderId).OnDelete(DeleteBehavior.SetNull);
            entity.HasMany(e => e.Cards)
                .WithOne(c => c.Collection)
                .HasForeignKey(c => c.CollectionId)
                .OnDelete(DeleteBehavior.Cascade);

            // Indexes
            entity.HasIndex(e => e.UserId);
            entity.HasIndex(e => new { e.UserId, e.Name });
            // EF emits a bare IsDeck predicate, so SQLite cannot use it as a leading search key.
            entity.HasIndex(e => e.CommanderOracleId).HasFilter("\"CommanderOracleId\" IS NOT NULL");
        });

        // CollectionCard
        modelBuilder.Entity<CollectionCard>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.CollectionId).IsRequired();
            entity.Property(e => e.OracleId).IsRequired().HasMaxLength(256);
            entity.Property(e => e.ScryfallId).HasMaxLength(256);
            entity.Property(e => e.Quantity).IsRequired();
            entity.Property(e => e.QuantityFoil).IsRequired();
            entity.Property(e => e.QuantityEtched).HasDefaultValue(0);
            entity.Property(e => e.FinishMetadataJson).HasDefaultValue("{}");
            entity.Property(e => e.Notes).HasMaxLength(1000);
            entity.Property(e => e.TagsJson).HasDefaultValue("[]");
            entity.Property(e => e.CategoryIds).HasDefaultValueSql("'[]'");
            entity.Property(e => e.Language).HasDefaultValue("en").HasMaxLength(8);
            entity.Property(e => e.Board).IsRequired().HasDefaultValue("main");
            entity.Property(e => e.AddedAt).IsRequired();

            // Relationships
            entity.HasOne(e => e.Collection)
                .WithMany(c => c.Cards)
                .HasForeignKey(e => e.CollectionId)
                .OnDelete(DeleteBehavior.Cascade);

            // Indexes — one entry per (collection, printing, board); same card can appear in main+side+maybe
            entity.HasIndex(e => e.CollectionId);
            entity.HasIndex(e => new { e.CollectionId, e.OracleId });
            // Only constrains rows that pin a printing. SQLite treats NULLs as distinct,
            // so this index silently permitted any number of duplicate *unpinned* rows
            // for one card — and unpinned rows are the majority (decks rarely pin a
            // printing). The filtered companion below covers them.
            entity.HasIndex(e => new { e.CollectionId, e.ScryfallId, e.Board, e.Language }).IsUnique();
            // One unpinned row per (collection, card, board). Filtered so it applies only
            // where ScryfallId IS NULL, leaving the index above to police pinned rows.
            entity.HasIndex(e => new { e.CollectionId, e.OracleId, e.Board, e.Language })
                  .IsUnique()
                  .HasFilter("\"ScryfallId\" IS NULL")
                  .HasDatabaseName("IX_CollectionCards_Unpinned_Unique");

            // A row names at most one of its owner's storage locations (#122). SetNull is the
            // database's guard; StorageLocationService clears the rows itself before deleting.
            entity.HasOne<StorageLocation>()
                .WithMany()
                .HasForeignKey(e => e.StorageLocationId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.HasIndex(e => e.StorageLocationId);
        });

        // StorageLocation — a user's boxes and binders (#122). Names are unique per user
        // without case (NOCASE), so "Box A" and "box a" are one location.
        modelBuilder.Entity<StorageLocation>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.UserId).IsRequired().HasMaxLength(256);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(StorageLocation.NameMaxLength).UseCollation("NOCASE");
            entity.HasIndex(e => new { e.UserId, e.Name }).IsUnique();
        });

        // CardPriceSnapshot — daily price history for printings owned in collections
        modelBuilder.Entity<CardPriceSnapshot>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.ScryfallId).IsRequired().HasMaxLength(256);
            entity.Property(e => e.CapturedAt).IsRequired();

            // One row per printing per day; the history query reads by printing ordered
            // by date, which this index also serves.
            entity.HasIndex(e => new { e.ScryfallId, e.CapturedAt }).IsUnique();
            entity.HasIndex(e => e.CapturedAt); // supports the retention sweep
        });

        // CollectionValueSnapshot — daily total value per collection (#118). The cascade means
        // the purge and account deletion, which delete Collections rows, take the series too.
        modelBuilder.Entity<CollectionValueSnapshot>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasOne<Collection>().WithMany().HasForeignKey(e => e.CollectionId).OnDelete(DeleteBehavior.Cascade);
            // One row per collection per day; the history read is by collection ordered by date.
            entity.HasIndex(e => new { e.CollectionId, e.CapturedAt }).IsUnique();
            entity.HasIndex(e => e.CapturedAt); // supports the retention sweep
        });

        // CollectionCardEvent — append-only audit trail behind the card modal's History tab
        modelBuilder.Entity<CollectionCardEvent>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.UserId).IsRequired().HasMaxLength(256);
            entity.Property(e => e.CollectionId).IsRequired();
            entity.Property(e => e.CollectionName).IsRequired().HasMaxLength(256);
            entity.Property(e => e.IsDeck).IsRequired().HasDefaultValue(false);
            entity.Property(e => e.OracleId).IsRequired().HasMaxLength(256);
            entity.Property(e => e.ScryfallId).HasMaxLength(256);
            entity.Property(e => e.SetCode).HasMaxLength(16);
            entity.Property(e => e.Board).IsRequired().HasDefaultValue("main");
            entity.Property(e => e.EventType).IsRequired();
            entity.Property(e => e.CounterpartCollectionName).HasMaxLength(256);
            entity.Property(e => e.CreatedAt).IsRequired();

            // Deliberately NO foreign key to Collections. A cascade would delete the
            // history when the collection goes, and "what happened to this card" is most
            // worth asking precisely about a collection that no longer exists. The
            // denormalised UserId/CollectionName make the row stand on its own.

            // The only read: one user's events for one card, newest first.
            entity.HasIndex(e => new { e.UserId, e.OracleId, e.CreatedAt });
        });

        // CardSynergyScore
        modelBuilder.Entity<CardSynergyScore>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.CommanderOracleId).IsRequired().HasMaxLength(256);
            entity.Property(e => e.CardOracleId).IsRequired().HasMaxLength(256);
            entity.Property(e => e.Score).IsRequired();
            entity.Property(e => e.Reason).IsRequired().HasMaxLength(500);
            entity.Property(e => e.ModelVersion).IsRequired().HasMaxLength(64);
            entity.Property(e => e.CreatedAt).IsRequired();
            // Model version is part of the identity, not just a stamp. A card now has a
            // score per scoring mode -- ideal, and one per distinct deck shape -- and
            // keying without the version made writing a deck-aware score clobber the
            // ideal one for the same pair.
            entity.HasIndex(e => new { e.CommanderOracleId, e.CardOracleId, e.ModelVersion }).IsUnique();
        });

        // AiResponseCache
        modelBuilder.Entity<AiResponseCache>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Kind).IsRequired().HasMaxLength(32);
            entity.Property(e => e.CacheKey).IsRequired().HasMaxLength(64);
            entity.Property(e => e.PayloadJson).IsRequired().HasColumnType("TEXT");
            entity.Property(e => e.ModelVersion).IsRequired().HasMaxLength(64);
            entity.Property(e => e.CreatedAt).IsRequired();

            // Lookup is always (kind, key, model version); unique so a hit is unambiguous.
            entity.HasIndex(e => new { e.Kind, e.CacheKey, e.ModelVersion }).IsUnique();
            entity.HasIndex(e => e.CreatedAt); // supports TTL sweeps
        });

        // ForumPost
        modelBuilder.Entity<ForumPost>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.DeckId).IsRequired();
            entity.Property(e => e.AuthorId).IsRequired().HasMaxLength(256);
            entity.Property(e => e.AuthorUsername).IsRequired().HasMaxLength(64);
            entity.Property(e => e.Description).HasMaxLength(2000);
            entity.Property(e => e.PublishedAt).IsRequired();
            entity.Property(e => e.UpdatedAt).IsRequired();

            entity.HasMany(e => e.Comments)
                .WithOne(c => c.ForumPost)
                .HasForeignKey(c => c.ForumPostId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(e => e.DeckId).IsUnique();
            entity.HasIndex(e => e.AuthorId);
            entity.HasIndex(e => e.PublishedAt);
        });

        // ForumComment
        modelBuilder.Entity<ForumComment>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.ForumPostId).IsRequired();
            entity.Property(e => e.AuthorId).IsRequired().HasMaxLength(256);
            entity.Property(e => e.AuthorUsername).IsRequired().HasMaxLength(64);
            entity.Property(e => e.Content).IsRequired().HasMaxLength(4000);
            entity.Property(e => e.CreatedAt).IsRequired();
            entity.Property(e => e.UpdatedAt).IsRequired();

            entity.HasOne(e => e.ForumPost)
                .WithMany(p => p.Comments)
                .HasForeignKey(e => e.ForumPostId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(e => e.ForumPostId);
            entity.HasIndex(e => new { e.AuthorId, e.CreatedAt });
        });

        // LifeMatch
        modelBuilder.Entity<LifeMatch>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.RecordedByUserId).IsRequired();
            entity.Property(e => e.StartedAt).IsRequired();
            entity.Property(e => e.RecordedAt).IsRequired();
            entity.Property(e => e.StartingLife).IsRequired();

            entity.HasMany(e => e.Seats)
                .WithOne(s => s.Match)
                .HasForeignKey(s => s.MatchId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(e => e.RecordedAt);

            // One stored game per counter game: what makes a retried filing a no-op.
            entity.HasIndex(e => e.ClientMatchId)
                .IsUnique()
                .HasFilter("\"ClientMatchId\" IS NOT NULL");
        });

        // LifeMatchSeat
        modelBuilder.Entity<LifeMatchSeat>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.MatchId).IsRequired();
            entity.Property(e => e.Seat).IsRequired();
            entity.Property(e => e.DisplayName).IsRequired().HasMaxLength(40);
            entity.Property(e => e.Won).IsRequired();
            entity.Property(e => e.FinalLife).IsRequired();

            // Stored as its name, not its ordinal. A row that says "CommanderDamage" stays
            // readable if the enum is ever reordered, and is legible in a raw db dump.
            entity.Property(e => e.LossReason)
                .IsRequired()
                .HasConversion<string>()
                .HasMaxLength(32);

            // One seat number per match, and one appearance per account per match. The
            // second is what stops a record being padded by seating the same player twice.
            entity.HasIndex(e => new { e.MatchId, e.Seat }).IsUnique();
            entity.HasIndex(e => new { e.MatchId, e.UserId })
                .IsUnique()
                .HasFilter("\"UserId\" IS NOT NULL");

            // The read this table exists for: one player's record.
            entity.HasIndex(e => e.UserId);
        });

        // LifeSeatToken — a seat sign-in, spent when its game is filed.
        modelBuilder.Entity<LifeSeatToken>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.UserId);
            entity.HasIndex(e => e.ExpiresAt);
            entity.HasOne<User>().WithMany().HasForeignKey(e => e.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        ConfigureContentSafety(modelBuilder);
    }

    /// <summary>
    /// Reports, per-member hides, blocks and the moderation log (MtgEngine#139). Enums are
    /// stored by name, like <c>LossReason</c>. No foreign keys: a target can be a post, a
    /// comment or a user, and account deletion removes the rows that name the account itself.
    /// </summary>
    private static void ConfigureContentSafety(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ContentReport>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.ReporterId).IsRequired().HasMaxLength(256);
            entity.Property(e => e.Kind).IsRequired().HasConversion<string>().HasMaxLength(16);
            entity.Property(e => e.TargetId).IsRequired().HasMaxLength(64);
            entity.Property(e => e.Reason).IsRequired().HasConversion<string>().HasMaxLength(16);
            entity.Property(e => e.Note).HasMaxLength(500);
            entity.Property(e => e.CreatedAt).IsRequired();

            // One report per member per target: what makes a retried report a no-op.
            entity.HasIndex(e => new { e.ReporterId, e.Kind, e.TargetId }).IsUnique();
            // The moderation queue reads open reports grouped by target.
            entity.HasIndex(e => new { e.ResolvedAt, e.Kind, e.TargetId });
        });

        modelBuilder.Entity<HiddenContent>(entity =>
        {
            entity.HasKey(e => new { e.UserId, e.Kind, e.TargetId });
            entity.Property(e => e.UserId).HasMaxLength(256);
            entity.Property(e => e.Kind).HasConversion<string>().HasMaxLength(16);
            entity.Property(e => e.HiddenAt).IsRequired();
        });

        modelBuilder.Entity<UserBlock>(entity =>
        {
            entity.HasKey(e => new { e.BlockerId, e.BlockedId });
            entity.Property(e => e.BlockerId).HasMaxLength(256);
            entity.Property(e => e.BlockedId).HasMaxLength(256);
            entity.Property(e => e.CreatedAt).IsRequired();
            entity.HasIndex(e => e.BlockedId);
        });

        modelBuilder.Entity<ModerationAction>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.ModeratorId).IsRequired().HasMaxLength(256);
            entity.Property(e => e.Action).IsRequired().HasConversion<string>().HasMaxLength(16);
            entity.Property(e => e.Kind).IsRequired().HasConversion<string>().HasMaxLength(16);
            entity.Property(e => e.TargetId).IsRequired().HasMaxLength(64);
            entity.Property(e => e.Note).HasMaxLength(500);
            entity.Property(e => e.CreatedAt).IsRequired();
            entity.HasIndex(e => e.CreatedAt);
        });
    }
}
