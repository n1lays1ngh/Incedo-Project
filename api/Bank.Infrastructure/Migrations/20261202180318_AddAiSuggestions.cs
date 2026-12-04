using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Bank.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddAiSuggestions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AiSuggestions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TicketId = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Summary = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    DraftReply = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    Sentiment = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    SentimentScore = table.Column<double>(type: "double precision", nullable: true),
                    Category = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    CategoryScore = table.Column<double>(type: "double precision", nullable: true),
                    Actions = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    LowConfidence = table.Column<bool>(type: "boolean", nullable: false),
                    DecisionProvider = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    WriterProvider = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    DecisionError = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    WriterError = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    LatencyMs = table.Column<int>(type: "integer", nullable: false),
                    DecisionLatencyMs = table.Column<int>(type: "integer", nullable: true),
                    WriterLatencyMs = table.Column<int>(type: "integer", nullable: true),
                    FinalReply = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    RepliedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AiSuggestions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AiSuggestions_Tickets_TicketId",
                        column: x => x.TicketId,
                        principalTable: "Tickets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AiSuggestions_Users_AgentId",
                        column: x => x.AgentId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AiSuggestions_AgentId",
                table: "AiSuggestions",
                column: "AgentId");

            migrationBuilder.CreateIndex(
                name: "IX_AiSuggestions_TicketId_CreatedAt",
                table: "AiSuggestions",
                columns: new[] { "TicketId", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AiSuggestions");
        }
    }
}
