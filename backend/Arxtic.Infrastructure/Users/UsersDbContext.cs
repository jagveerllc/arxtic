using Arxtic.Domain.Users;
using Jagveer.Platform.Runtime.Accounts;
using Jagveer.Platform.Runtime.Downloads;
using Jagveer.Platform.Runtime.Push;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Users;

/// <summary>People, and what the app keeps to follow Accounts.</summary>
public class UsersDbContext : DbContext
{
    public UsersDbContext(DbContextOptions<UsersDbContext> options)
        : base(options)
    {
    }

    public DbSet<User> Users => Set<User>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(builder =>
        {
            builder.ToTable("Users");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id)
                   .ValueGeneratedNever();
            builder.HasIndex(x => x.Sub).IsUnique();
            builder.Property(x => x.Sub).HasMaxLength(255).IsRequired();
            builder.Property(x => x.Name).HasMaxLength(200);
            builder.Property(x => x.Email).HasMaxLength(320);
            builder.Property(x => x.PictureUrl).HasMaxLength(2048);
            builder.Ignore(x => x.DisplayName);
        });

        modelBuilder.AddAccountTables();
        modelBuilder.AddDownloadTable();
        // Deleting an account deletes its devices, because they are here.
        modelBuilder.AddPushTables();
    }
}
