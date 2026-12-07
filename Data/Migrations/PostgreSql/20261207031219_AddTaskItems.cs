using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BitSprint.Data.Migrations.PostgreSql;

/// <inheritdoc />
public partial class _20261207031219_AddTaskItems : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "TaskItems",
            schema: "bitsprint",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                WorkItemId = table.Column<Guid>(type: "uuid", nullable: false),
                Title = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Priority = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                DueDate = table.Column<DateOnly>(type: "date", nullable: true),
                CompletedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_TaskItems", x => x.Id);
                table.CheckConstraint("CK_TaskItems_Description_NotBlank", "\"Description\" IS NULL OR btrim(\"Description\") <> ''");
                table.CheckConstraint("CK_TaskItems_Priority_Valid", "\"Priority\" IN ('Low', 'Medium', 'High')");
                table.CheckConstraint("CK_TaskItems_Status_Valid", "\"Status\" IN ('ToDo', 'InProgress', 'Done')");
                table.CheckConstraint("CK_TaskItems_Title_NotBlank", "btrim(\"Title\") <> ''");
                table.ForeignKey(
                    name: "FK_TaskItems_WorkItems_WorkItemId",
                    column: x => x.WorkItemId,
                    principalSchema: "bitsprint",
                    principalTable: "WorkItems",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_TaskItems_DueDate",
            schema: "bitsprint",
            table: "TaskItems",
            column: "DueDate");

        migrationBuilder.CreateIndex(
            name: "IX_TaskItems_WorkItemId_Status",
            schema: "bitsprint",
            table: "TaskItems",
            columns: new[] { "WorkItemId", "Status" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "TaskItems",
            schema: "bitsprint");
    }
}
