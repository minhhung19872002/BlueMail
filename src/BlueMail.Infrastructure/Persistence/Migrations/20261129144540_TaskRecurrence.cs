using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TaskRecurrence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "previous_task_id",
                schema: "cal",
                table: "tasks",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "recurrence",
                schema: "cal",
                table: "tasks",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_tasks_previous_task_id",
                schema: "cal",
                table: "tasks",
                column: "previous_task_id",
                unique: true,
                filter: "previous_task_id IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_tasks_previous_task_id",
                schema: "cal",
                table: "tasks");

            migrationBuilder.DropColumn(
                name: "previous_task_id",
                schema: "cal",
                table: "tasks");

            migrationBuilder.DropColumn(
                name: "recurrence",
                schema: "cal",
                table: "tasks");
        }
    }
}
