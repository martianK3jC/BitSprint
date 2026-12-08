using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BitSprint.Data.Migrations.PostgreSql;

public partial class _20261208071500_AddDeadlineTimes : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<TimeOnly>(
            name: "DueTime",
            schema: "bitsprint",
            table: "WorkItems",
            type: "time without time zone",
            nullable: true);

        migrationBuilder.AddCheckConstraint(
            name: "CK_WorkItems_DueTime_RequiresDate",
            schema: "bitsprint",
            table: "WorkItems",
            sql: "\"DueTime\" IS NULL OR \"DueDate\" IS NOT NULL");

        migrationBuilder.AddColumn<TimeOnly>(
            name: "DueTime",
            schema: "bitsprint",
            table: "TaskItems",
            type: "time without time zone",
            nullable: true);

        migrationBuilder.AddCheckConstraint(
            name: "CK_TaskItems_DueTime_RequiresDate",
            schema: "bitsprint",
            table: "TaskItems",
            sql: "\"DueTime\" IS NULL OR \"DueDate\" IS NOT NULL");

        migrationBuilder.AddColumn<TimeOnly>(
            name: "TargetTime",
            schema: "bitsprint",
            table: "Milestones",
            type: "time without time zone",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "CK_WorkItems_DueTime_RequiresDate",
            schema: "bitsprint",
            table: "WorkItems");

        migrationBuilder.DropColumn(
            name: "DueTime",
            schema: "bitsprint",
            table: "WorkItems");

        migrationBuilder.DropCheckConstraint(
            name: "CK_TaskItems_DueTime_RequiresDate",
            schema: "bitsprint",
            table: "TaskItems");

        migrationBuilder.DropColumn(
            name: "DueTime",
            schema: "bitsprint",
            table: "TaskItems");

        migrationBuilder.DropColumn(
            name: "TargetTime",
            schema: "bitsprint",
            table: "Milestones");
    }
}
