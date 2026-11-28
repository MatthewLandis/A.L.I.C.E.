using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ALICE.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddClaudeSession : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ClaudeSessionId",
                table: "Conversations",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ClaudeSessionId",
                table: "Conversations");
        }
    }
}
