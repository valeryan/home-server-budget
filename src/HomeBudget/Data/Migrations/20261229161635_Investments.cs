using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomeBudget.Data.Migrations
{
    /// <inheritdoc />
    public partial class Investments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "InvestmentPlans",
                columns: table => new
                {
                    AccountId = table.Column<int>(type: "INTEGER", nullable: false),
                    Often = table.Column<string>(type: "TEXT", nullable: false),
                    Pay = table.Column<long>(type: "INTEGER", nullable: true),
                    Percent = table.Column<long>(type: "INTEGER", nullable: true),
                    Amount = table.Column<long>(type: "INTEGER", nullable: false),
                    Employer = table.Column<long>(type: "INTEGER", nullable: false),
                    MatchRate = table.Column<long>(type: "INTEGER", nullable: true),
                    MatchUpTo = table.Column<long>(type: "INTEGER", nullable: true),
                    Spends = table.Column<long>(type: "INTEGER", nullable: false),
                    Growth = table.Column<long>(type: "INTEGER", nullable: false),
                    Invested = table.Column<long>(type: "INTEGER", nullable: false),
                    Until = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InvestmentPlans", x => x.AccountId);
                    table.ForeignKey(
                        name: "FK_InvestmentPlans_Accounts_AccountId",
                        column: x => x.AccountId,
                        principalTable: "Accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "InvestmentLoan",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AccountId = table.Column<int>(type: "INTEGER", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Owed = table.Column<long>(type: "INTEGER", nullable: false),
                    OwedOn = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    Borrowed = table.Column<long>(type: "INTEGER", nullable: true),
                    BorrowedOn = table.Column<DateOnly>(type: "TEXT", nullable: true),
                    Payment = table.Column<long>(type: "INTEGER", nullable: false),
                    InterestRate = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InvestmentLoan", x => x.Id);
                    table.ForeignKey(
                        name: "FK_InvestmentLoan_InvestmentPlans_AccountId",
                        column: x => x.AccountId,
                        principalTable: "InvestmentPlans",
                        principalColumn: "AccountId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_InvestmentLoan_AccountId",
                table: "InvestmentLoan",
                column: "AccountId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "InvestmentLoan");

            migrationBuilder.DropTable(
                name: "InvestmentPlans");
        }
    }
}
