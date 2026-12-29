using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomeBudget.Data.Migrations
{
    /// <inheritdoc />
    public partial class SetAside : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "TowardCategoryId",
                table: "SplitLines",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "TowardCategoryId",
                table: "Rules",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_SplitLines_TowardCategoryId",
                table: "SplitLines",
                column: "TowardCategoryId");

            migrationBuilder.CreateIndex(
                name: "IX_Rules_TowardCategoryId",
                table: "Rules",
                column: "TowardCategoryId");

            migrationBuilder.AddForeignKey(
                name: "FK_Rules_Categories_TowardCategoryId",
                table: "Rules",
                column: "TowardCategoryId",
                principalTable: "Categories",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_SplitLines_Categories_TowardCategoryId",
                table: "SplitLines",
                column: "TowardCategoryId",
                principalTable: "Categories",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Rules_Categories_TowardCategoryId",
                table: "Rules");

            migrationBuilder.DropForeignKey(
                name: "FK_SplitLines_Categories_TowardCategoryId",
                table: "SplitLines");

            migrationBuilder.DropIndex(
                name: "IX_SplitLines_TowardCategoryId",
                table: "SplitLines");

            migrationBuilder.DropIndex(
                name: "IX_Rules_TowardCategoryId",
                table: "Rules");

            migrationBuilder.DropColumn(
                name: "TowardCategoryId",
                table: "SplitLines");

            migrationBuilder.DropColumn(
                name: "TowardCategoryId",
                table: "Rules");
        }
    }
}
