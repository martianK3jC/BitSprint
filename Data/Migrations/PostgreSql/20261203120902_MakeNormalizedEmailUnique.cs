using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BitSprint.Data.Migrations.PostgreSql;

/// <inheritdoc />
public partial class _20261203120902_MakeNormalizedEmailUnique : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "EmailIndex",
            schema: "bitsprint",
            table: "AspNetUsers");

        migrationBuilder.CreateIndex(
            name: "EmailIndex",
            schema: "bitsprint",
            table: "AspNetUsers",
            column: "NormalizedEmail",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "EmailIndex",
            schema: "bitsprint",
            table: "AspNetUsers");

        migrationBuilder.CreateIndex(
            name: "EmailIndex",
            schema: "bitsprint",
            table: "AspNetUsers",
            column: "NormalizedEmail");
    }
}
