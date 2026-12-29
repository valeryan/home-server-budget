using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomeBudget.Data.Migrations
{
    /// <inheritdoc />
    public partial class BankReconnect : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsMissing",
                table: "BankAccounts",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            // Reads the last 90 days again, because descriptions now keep the bank's own spacing.
            migrationBuilder.Sql("UPDATE BankAccounts SET LoadedThrough = NULL; UPDATE BankConnections SET LastChecked = NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "IsMissing",
                table: "BankAccounts");
        }
    }
}
