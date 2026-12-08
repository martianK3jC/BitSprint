using BitSprint.Models;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace BitSprint.Data;

public class PostgresIdentityDbContext(DbContextOptions<PostgresIdentityDbContext> options)
    : IdentityDbContext<ApplicationUser>(options)
{
    public const string Schema = "bitsprint";

    public DbSet<WorkItem> WorkItems => Set<WorkItem>();
    public DbSet<TaskItem> TaskItems => Set<TaskItem>();
    public DbSet<Milestone> Milestones => Set<Milestone>();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        // These events can expose SQL, connection targets, or provider exceptions.
        // Handled storage failures are logged by the application with sanitized details.
        optionsBuilder.ConfigureWarnings(warnings => warnings
            .Ignore(RelationalEventId.CommandError, RelationalEventId.ConnectionError)
            .Ignore(CoreEventId.QueryIterationFailed));
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.HasDefaultSchema(Schema);
        builder.Entity<ApplicationUser>()
            .HasIndex(user => user.NormalizedEmail)
            .IsUnique();

        builder.Entity<WorkItem>(entity =>
        {
            entity.ToTable("WorkItems", table =>
            {
                table.HasCheckConstraint("CK_WorkItems_Title_NotBlank", "btrim(\"Title\") <> ''");
                table.HasCheckConstraint("CK_WorkItems_Description_NotBlank", "\"Description\" IS NULL OR btrim(\"Description\") <> ''");
                table.HasCheckConstraint("CK_WorkItems_DueTime_RequiresDate", "\"DueTime\" IS NULL OR \"DueDate\" IS NOT NULL");
                table.HasCheckConstraint("CK_WorkItems_Type_Valid", "\"Type\" IN ('Project', 'Assignment')");
            });

            entity.HasKey(item => item.Id);

            entity.Property(item => item.OwnerId)
                .IsRequired();

            entity.Property(item => item.Title)
                .HasMaxLength(100)
                .IsRequired();

            entity.Property(item => item.Type)
                .HasConversion<string>()
                .HasMaxLength(32)
                .IsRequired();

            entity.Property(item => item.Description)
                .HasMaxLength(1000);

            entity.Property(item => item.DueDate)
                .HasColumnType("date");

            entity.Property(item => item.DueTime)
                .HasColumnType("time without time zone");

            entity.Property(item => item.CreatedAtUtc)
                .IsRequired();

            entity.Property(item => item.UpdatedAtUtc)
                .IsRequired();

            entity.HasOne<ApplicationUser>()
                .WithMany()
                .HasForeignKey(item => item.OwnerId)
                .IsRequired()
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(item => new { item.OwnerId, item.CreatedAtUtc })
                .HasDatabaseName("IX_WorkItems_OwnerId_CreatedAtUtc");
        });

        builder.Entity<TaskItem>(entity =>
        {
            entity.ToTable("TaskItems", table =>
            {
                table.HasCheckConstraint("CK_TaskItems_Title_NotBlank", "btrim(\"Title\") <> ''");
                table.HasCheckConstraint("CK_TaskItems_Description_NotBlank", "\"Description\" IS NULL OR btrim(\"Description\") <> ''");
                table.HasCheckConstraint("CK_TaskItems_DueTime_RequiresDate", "\"DueTime\" IS NULL OR \"DueDate\" IS NOT NULL");
                table.HasCheckConstraint("CK_TaskItems_Status_Valid", "\"Status\" IN ('ToDo', 'InProgress', 'Done')");
                table.HasCheckConstraint("CK_TaskItems_Priority_Valid", "\"Priority\" IN ('Low', 'Medium', 'High')");
            });

            entity.HasKey(item => item.Id);

            entity.Property(item => item.WorkItemId)
                .IsRequired();

            entity.Property(item => item.Title)
                .HasMaxLength(120)
                .IsRequired();

            entity.Property(item => item.Status)
                .IsConcurrencyToken()
                .HasConversion<string>()
                .HasMaxLength(32)
                .IsRequired();

            entity.Property(item => item.Priority)
                .HasConversion<string>()
                .HasMaxLength(32)
                .IsRequired();

            entity.Property(item => item.Description)
                .HasMaxLength(1000);

            entity.Property(item => item.DueDate)
                .HasColumnType("date");

            entity.Property(item => item.DueTime)
                .HasColumnType("time without time zone");

            entity.Property(item => item.CompletedAtUtc)
                .IsConcurrencyToken();

            entity.Property(item => item.CreatedAtUtc)
                .IsRequired();

            entity.Property(item => item.UpdatedAtUtc)
                .IsRequired();

            entity.HasOne(item => item.WorkItem)
                .WithMany(workItem => workItem.TaskItems)
                .HasForeignKey(item => item.WorkItemId)
                .IsRequired()
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(item => new { item.WorkItemId, item.Status })
                .HasDatabaseName("IX_TaskItems_WorkItemId_Status");

            entity.HasIndex(item => item.DueDate)
                .HasDatabaseName("IX_TaskItems_DueDate");
        });

        builder.Entity<Milestone>(entity =>
        {
            entity.ToTable("Milestones", table =>
            {
                table.HasCheckConstraint("CK_Milestones_Title_NotBlank", "btrim(\"Title\") <> ''");
                table.HasCheckConstraint(
                    "CK_Milestones_Completion_Consistent",
                    "(\"IsCompleted\" AND \"CompletedAtUtc\" IS NOT NULL) OR (NOT \"IsCompleted\" AND \"CompletedAtUtc\" IS NULL)");
            });

            entity.HasKey(item => item.Id);

            entity.Property(item => item.WorkItemId)
                .IsRequired();

            entity.Property(item => item.Title)
                .HasMaxLength(100)
                .IsRequired();

            entity.Property(item => item.TargetDate)
                .HasColumnType("date")
                .IsRequired();

            entity.Property(item => item.TargetTime)
                .HasColumnType("time without time zone");

            entity.Property(item => item.IsCompleted)
                .IsConcurrencyToken()
                .IsRequired();

            entity.Property(item => item.CompletedAtUtc)
                .IsConcurrencyToken();

            entity.Property(item => item.CreatedAtUtc)
                .IsRequired();

            entity.HasOne(item => item.WorkItem)
                .WithMany(workItem => workItem.Milestones)
                .HasForeignKey(item => item.WorkItemId)
                .IsRequired()
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(item => new { item.WorkItemId, item.TargetDate })
                .HasDatabaseName("IX_Milestones_WorkItemId_TargetDate");
        });
    }
}
