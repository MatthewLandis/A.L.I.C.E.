using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ALICE.Server.Migrations
{
    /// <inheritdoc />
    public partial class ProvenanceAndUsage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "CachedTokens",
                table: "Messages",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "InputTokens",
                table: "Messages",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "OutputTokens",
                table: "Messages",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ReasoningTokens",
                table: "Messages",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MessageId",
                table: "Memories",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Memories_MessageId",
                table: "Memories",
                column: "MessageId");

            migrationBuilder.AddForeignKey(
                name: "FK_Memories_Messages_MessageId",
                table: "Memories",
                column: "MessageId",
                principalTable: "Messages",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Memories_Messages_MessageId",
                table: "Memories");

            migrationBuilder.DropIndex(
                name: "IX_Memories_MessageId",
                table: "Memories");

            migrationBuilder.DropColumn(
                name: "CachedTokens",
                table: "Messages");

            migrationBuilder.DropColumn(
                name: "InputTokens",
                table: "Messages");

            migrationBuilder.DropColumn(
                name: "OutputTokens",
                table: "Messages");

            migrationBuilder.DropColumn(
                name: "ReasoningTokens",
                table: "Messages");

            migrationBuilder.DropColumn(
                name: "MessageId",
                table: "Memories");
        }
    }
}
