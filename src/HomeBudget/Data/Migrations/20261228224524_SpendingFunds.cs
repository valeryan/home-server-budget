using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomeBudget.Data.Migrations
{
    /// <inheritdoc />
    public partial class SpendingFunds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Rules_RecurringItems_SpendingLimitId",
                table: "Rules");

            migrationBuilder.DropForeignKey(
                name: "FK_SplitLines_RecurringItems_SpendingLimitId",
                table: "SplitLines");

            migrationBuilder.RenameColumn(
                name: "SpendingLimitId",
                table: "SplitLines",
                newName: "SpendingFundId");

            migrationBuilder.RenameIndex(
                name: "IX_SplitLines_SpendingLimitId",
                table: "SplitLines",
                newName: "IX_SplitLines_SpendingFundId");

            migrationBuilder.RenameColumn(
                name: "SpendingLimitId",
                table: "Rules",
                newName: "SpendingFundId");

            migrationBuilder.RenameIndex(
                name: "IX_Rules_SpendingLimitId",
                table: "Rules",
                newName: "IX_Rules_SpendingFundId");

            migrationBuilder.AddColumn<string>(
                name: "BankNames",
                table: "BankConnections",
                type: "TEXT",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FundLength",
                table: "Accounts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "FundCategory",
                columns: table => new
                {
                    RecurringItemId = table.Column<int>(type: "INTEGER", nullable: false),
                    CategoryId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FundCategory", x => new { x.RecurringItemId, x.CategoryId });
                    table.ForeignKey(
                        name: "FK_FundCategory_Categories_CategoryId",
                        column: x => x.CategoryId,
                        principalTable: "Categories",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_FundCategory_RecurringItems_RecurringItemId",
                        column: x => x.RecurringItemId,
                        principalTable: "RecurringItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PatternAnswers",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Key = table.Column<string>(type: "TEXT", maxLength: 600, nullable: false),
                    Kind = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PatternAnswers", x => x.Id);
                });

            // What was already answered in the guide is kept, under its new name.
            migrationBuilder.Sql("INSERT INTO PatternAnswers (Id, \"Key\", Kind) SELECT Id, \"Key\", 'NotRecurring' FROM NotRecurring;");
            migrationBuilder.Sql("UPDATE RecurringItems SET Kind = 'SpendingFund' WHERE Kind = 'SpendingLimit';");

            migrationBuilder.DropTable(
                name: "NotRecurring");

            migrationBuilder.CreateIndex(
                name: "IX_FundCategory_CategoryId",
                table: "FundCategory",
                column: "CategoryId");

            migrationBuilder.CreateIndex(
                name: "IX_PatternAnswers_Key",
                table: "PatternAnswers",
                column: "Key",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_Rules_RecurringItems_SpendingFundId",
                table: "Rules",
                column: "SpendingFundId",
                principalTable: "RecurringItems",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_SplitLines_RecurringItems_SpendingFundId",
                table: "SplitLines",
                column: "SpendingFundId",
                principalTable: "RecurringItems",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Rules_RecurringItems_SpendingFundId",
                table: "Rules");

            migrationBuilder.DropForeignKey(
                name: "FK_SplitLines_RecurringItems_SpendingFundId",
                table: "SplitLines");

            migrationBuilder.DropTable(
                name: "FundCategory");

            migrationBuilder.DropColumn(
                name: "BankNames",
                table: "BankConnections");

            migrationBuilder.DropColumn(
                name: "FundLength",
                table: "Accounts");

            migrationBuilder.RenameColumn(
                name: "SpendingFundId",
                table: "SplitLines",
                newName: "SpendingLimitId");

            migrationBuilder.RenameIndex(
                name: "IX_SplitLines_SpendingFundId",
                table: "SplitLines",
                newName: "IX_SplitLines_SpendingLimitId");

            migrationBuilder.RenameColumn(
                name: "SpendingFundId",
                table: "Rules",
                newName: "SpendingLimitId");

            migrationBuilder.RenameIndex(
                name: "IX_Rules_SpendingFundId",
                table: "Rules",
                newName: "IX_Rules_SpendingLimitId");

            migrationBuilder.CreateTable(
                name: "NotRecurring",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Key = table.Column<string>(type: "TEXT", maxLength: 600, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NotRecurring", x => x.Id);
                });

            migrationBuilder.Sql("INSERT INTO NotRecurring (Id, \"Key\") SELECT Id, \"Key\" FROM PatternAnswers WHERE Kind = 'NotRecurring';");
            migrationBuilder.Sql("UPDATE RecurringItems SET Kind = 'SpendingLimit' WHERE Kind = 'SpendingFund';");

            migrationBuilder.DropTable(
                name: "PatternAnswers");

            migrationBuilder.CreateIndex(
                name: "IX_NotRecurring_Key",
                table: "NotRecurring",
                column: "Key",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_Rules_RecurringItems_SpendingLimitId",
                table: "Rules",
                column: "SpendingLimitId",
                principalTable: "RecurringItems",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_SplitLines_RecurringItems_SpendingLimitId",
                table: "SplitLines",
                column: "SpendingLimitId",
                principalTable: "RecurringItems",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }
    }
}
