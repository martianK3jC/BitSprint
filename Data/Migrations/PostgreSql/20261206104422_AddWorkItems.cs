using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BitSprint.Data.Migrations.PostgreSql;

/// <inheritdoc />
public partial class _20261206104422_AddWorkItems : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "WorkItems",
            schema: "bitsprint",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                OwnerId = table.Column<string>(type: "text", nullable: false),
                Title = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                DueDate = table.Column<DateOnly>(type: "date", nullable: true),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_WorkItems", x => x.Id);
                table.CheckConstraint("CK_WorkItems_Description_NotBlank", "\"Description\" IS NULL OR btrim(\"Description\") <> ''");
                table.CheckConstraint("CK_WorkItems_Title_NotBlank", "btrim(\"Title\") <> ''");
                table.CheckConstraint("CK_WorkItems_Type_Valid", "\"Type\" IN ('Project', 'Assignment')");
                table.ForeignKey(
                    name: "FK_WorkItems_AspNetUsers_OwnerId",
                    column: x => x.OwnerId,
                    principalSchema: "bitsprint",
                    principalTable: "AspNetUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_WorkItems_OwnerId_CreatedAtUtc",
            schema: "bitsprint",
            table: "WorkItems",
            columns: new[] { "OwnerId", "CreatedAtUtc" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "WorkItems",
            schema: "bitsprint");
    }
}
