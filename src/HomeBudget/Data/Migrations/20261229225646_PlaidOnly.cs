using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomeBudget.Data.Migrations
{
    /// <inheritdoc />
    public partial class PlaidOnly : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The app only reads banks through Plaid now. What came in another way stays, and its accounts can carry on with a new
            // connection. This is before the other steps, because SQLite makes the whole table again for those.
            migrationBuilder.Sql("""
                UPDATE BankAccounts SET ConnectionId = NULL, IsMissing = 1
                WHERE ConnectionId IS NULL OR ConnectionId IN (SELECT Id FROM BankConnections WHERE Service <> 'Plaid' OR ItemId IS NULL);
                DELETE FROM BankConnections WHERE Service <> 'Plaid' OR ItemId IS NULL;
                """);

            migrationBuilder.DropColumn(
                name: "RequestCount",
                table: "BankConnections");

            migrationBuilder.DropColumn(
                name: "RequestDay",
                table: "BankConnections");

            migrationBuilder.DropColumn(
                name: "Service",
                table: "BankConnections");

            migrationBuilder.AlterColumn<string>(
                name: "ItemId",
                table: "BankConnections",
                type: "TEXT",
                maxLength: 200,
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "TEXT",
                oldMaxLength: 200,
                oldNullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "ItemId",
                table: "BankConnections",
                type: "TEXT",
                maxLength: 200,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "TEXT",
                oldMaxLength: 200);

            migrationBuilder.AddColumn<int>(
                name: "RequestCount",
                table: "BankConnections",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateOnly>(
                name: "RequestDay",
                table: "BankConnections",
                type: "TEXT",
                nullable: false,
                defaultValue: new DateOnly(1, 1, 1));

            migrationBuilder.AddColumn<string>(
                name: "Service",
                table: "BankConnections",
                type: "TEXT",
                nullable: false,
                defaultValue: "Plaid");
        }
    }
}
