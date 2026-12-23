using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Learnexia.Modules.Learning.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class P3_15_AddQuizQuestionGenerationKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "GenerationKey",
                schema: "learning",
                table: "QuizQuestions",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "UX_QuizQuestions_GenerationKey",
                schema: "learning",
                table: "QuizQuestions",
                column: "GenerationKey",
                unique: true,
                filter: "\"GenerationKey\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_QuizQuestions_GenerationKey",
                schema: "learning",
                table: "QuizQuestions");

            migrationBuilder.DropColumn(
                name: "GenerationKey",
                schema: "learning",
                table: "QuizQuestions");
        }
    }
}
