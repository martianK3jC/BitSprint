using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BitSprint.Data.Migrations.PostgreSql;

/// <inheritdoc />
public partial class _20261207055157_AddMilestones : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Milestones",
            schema: "bitsprint",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                WorkItemId = table.Column<Guid>(type: "uuid", nullable: false),
                Title = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                TargetDate = table.Column<DateOnly>(type: "date", nullable: false),
                IsCompleted = table.Column<bool>(type: "boolean", nullable: false),
                CompletedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Milestones", x => x.Id);
                table.CheckConstraint("CK_Milestones_Completion_Consistent", "(\"IsCompleted\" AND \"CompletedAtUtc\" IS NOT NULL) OR (NOT \"IsCompleted\" AND \"CompletedAtUtc\" IS NULL)");
                table.CheckConstraint("CK_Milestones_Title_NotBlank", "btrim(\"Title\") <> ''");
                table.ForeignKey(
                    name: "FK_Milestones_WorkItems_WorkItemId",
                    column: x => x.WorkItemId,
                    principalSchema: "bitsprint",
                    principalTable: "WorkItems",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Milestones_WorkItemId_TargetDate",
            schema: "bitsprint",
            table: "Milestones",
            columns: new[] { "WorkItemId", "TargetDate" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Milestones",
            schema: "bitsprint");
    }
}
