using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ALICE.Server.Migrations
{
    /// <inheritdoc />
    public partial class RetryIdsAndCost : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ContextTokens",
                table: "Messages",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "CostUsd",
                table: "Messages",
                type: "numeric(12,6)",
                precision: 12,
                scale: 6,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RequestId",
                table: "Messages",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Messages_RequestId",
                table: "Messages",
                column: "RequestId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Messages_RequestId",
                table: "Messages");

            migrationBuilder.DropColumn(
                name: "ContextTokens",
                table: "Messages");

            migrationBuilder.DropColumn(
                name: "CostUsd",
                table: "Messages");

            migrationBuilder.DropColumn(
                name: "RequestId",
                table: "Messages");
        }
    }
}
