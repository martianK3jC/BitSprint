using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace BitSprint.Data;

public class PostgresIdentityDbContext(DbContextOptions<PostgresIdentityDbContext> options)
    : IdentityDbContext<ApplicationUser>(options)
{
    public const string Schema = "bitsprint";

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.HasDefaultSchema(Schema);
        builder.Entity<ApplicationUser>()
            .HasIndex(user => user.NormalizedEmail)
            .IsUnique();
    }
}
