using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiursoft.FMC.MySql.Migrations
{
    /// <inheritdoc />
    public partial class AddPeriodLockReopenAudit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ReopenReason",
                table: "AccountingPeriodLocks",
                type: "varchar(500)",
                maxLength: 500,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<DateTime>(
                name: "ReopenedAtUtc",
                table: "AccountingPeriodLocks",
                type: "datetime(6)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReopenedByUserId",
                table: "AccountingPeriodLocks",
                type: "varchar(255)",
                maxLength: 255,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_AccountingPeriodLocks_ReopenedByUserId",
                table: "AccountingPeriodLocks",
                column: "ReopenedByUserId");

            migrationBuilder.AddForeignKey(
                name: "FK_AccountingPeriodLocks_AspNetUsers_ReopenedByUserId",
                table: "AccountingPeriodLocks",
                column: "ReopenedByUserId",
                principalTable: "AspNetUsers",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_AccountingPeriodLocks_AspNetUsers_ReopenedByUserId",
                table: "AccountingPeriodLocks");

            migrationBuilder.DropIndex(
                name: "IX_AccountingPeriodLocks_ReopenedByUserId",
                table: "AccountingPeriodLocks");

            migrationBuilder.DropColumn(
                name: "ReopenReason",
                table: "AccountingPeriodLocks");

            migrationBuilder.DropColumn(
                name: "ReopenedAtUtc",
                table: "AccountingPeriodLocks");

            migrationBuilder.DropColumn(
                name: "ReopenedByUserId",
                table: "AccountingPeriodLocks");
        }
    }
}
