using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vouch.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class IdempotentMatchAcceptance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "SourceMatchId",
                table: "Conversations",
                type: "uuid",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE "Matches" m
                SET "ResultingConversationId" = NULL
                WHERE m."ResultingConversationId" IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM "Conversations" c WHERE c."Id" = m."ResultingConversationId");

                WITH ranked AS (
                    SELECT "Id", ROW_NUMBER() OVER (PARTITION BY "ResultingConversationId" ORDER BY "CreatedAt", "Id") AS rn
                    FROM "Matches"
                    WHERE "ResultingConversationId" IS NOT NULL
                )
                UPDATE "Matches" m
                SET "ResultingConversationId" = NULL
                FROM ranked r
                WHERE m."Id" = r."Id" AND r.rn > 1;

                UPDATE "Conversations" c
                SET "SourceMatchId" = m."Id"
                FROM "Matches" m
                WHERE m."ResultingConversationId" = c."Id" AND c."SourceMatchId" IS NULL;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_Matches_ResultingConversationId",
                table: "Matches",
                column: "ResultingConversationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Conversations_SourceMatchId",
                table: "Conversations",
                column: "SourceMatchId",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_Conversations_Matches_SourceMatchId",
                table: "Conversations",
                column: "SourceMatchId",
                principalTable: "Matches",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Conversations_Matches_SourceMatchId",
                table: "Conversations");

            migrationBuilder.DropIndex(
                name: "IX_Matches_ResultingConversationId",
                table: "Matches");

            migrationBuilder.DropIndex(
                name: "IX_Conversations_SourceMatchId",
                table: "Conversations");

            migrationBuilder.DropColumn(
                name: "SourceMatchId",
                table: "Conversations");
        }
    }
}
