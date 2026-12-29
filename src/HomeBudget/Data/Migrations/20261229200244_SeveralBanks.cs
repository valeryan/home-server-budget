using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomeBudget.Data.Migrations
{
    /// <inheritdoc />
    public partial class SeveralBanks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "Added",
                table: "BankConnections",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Cursor",
                table: "BankConnections",
                type: "TEXT",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsCollecting",
                table: "BankConnections",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "ItemId",
                table: "BankConnections",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastTried",
                table: "BankConnections",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "NeedsSignIn",
                table: "BankConnections",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Service",
                table: "BankConnections",
                type: "TEXT",
                nullable: false,
                defaultValue: "SimpleFin");

            migrationBuilder.AddColumn<int>(
                name: "ConnectionId",
                table: "BankAccounts",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "HasAll",
                table: "BankAccounts",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "SaidType",
                table: "BankAccounts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PlaidClients",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ClientId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    ProtectedSecret = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: false),
                    IsPractice = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlaidClients", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PlaidSignIns",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ProtectedLinkToken = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: false),
                    Started = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    ConnectionId = table.Column<int>(type: "INTEGER", nullable: true),
                    IsLeft = table.Column<bool>(type: "INTEGER", nullable: false),
                    Problem = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlaidSignIns", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PlaidSignIns_BankConnections_ConnectionId",
                        column: x => x.ConnectionId,
                        principalTable: "BankConnections",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateIndex(
                name: "IX_BankConnections_ItemId",
                table: "BankConnections",
                column: "ItemId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_BankAccounts_ConnectionId",
                table: "BankAccounts",
                column: "ConnectionId");

            migrationBuilder.CreateIndex(
                name: "IX_PlaidSignIns_ConnectionId",
                table: "PlaidSignIns",
                column: "ConnectionId");

            migrationBuilder.AddForeignKey(
                name: "FK_BankAccounts_BankConnections_ConnectionId",
                table: "BankAccounts",
                column: "ConnectionId",
                principalTable: "BankConnections",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            // There was only one connection, so every account came through it.
            migrationBuilder.Sql("UPDATE BankAccounts SET ConnectionId = (SELECT Id FROM BankConnections);");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_BankAccounts_BankConnections_ConnectionId",
                table: "BankAccounts");

            migrationBuilder.DropTable(
                name: "PlaidClients");

            migrationBuilder.DropTable(
                name: "PlaidSignIns");

            migrationBuilder.DropIndex(
                name: "IX_BankConnections_ItemId",
                table: "BankConnections");

            migrationBuilder.DropIndex(
                name: "IX_BankAccounts_ConnectionId",
                table: "BankAccounts");

            migrationBuilder.DropColumn(
                name: "Added",
                table: "BankConnections");

            migrationBuilder.DropColumn(
                name: "Cursor",
                table: "BankConnections");

            migrationBuilder.DropColumn(
                name: "IsCollecting",
                table: "BankConnections");

            migrationBuilder.DropColumn(
                name: "ItemId",
                table: "BankConnections");

            migrationBuilder.DropColumn(
                name: "LastTried",
                table: "BankConnections");

            migrationBuilder.DropColumn(
                name: "NeedsSignIn",
                table: "BankConnections");

            migrationBuilder.DropColumn(
                name: "Service",
                table: "BankConnections");

            migrationBuilder.DropColumn(
                name: "ConnectionId",
                table: "BankAccounts");

            migrationBuilder.DropColumn(
                name: "HasAll",
                table: "BankAccounts");

            migrationBuilder.DropColumn(
                name: "SaidType",
                table: "BankAccounts");
        }
    }
}
