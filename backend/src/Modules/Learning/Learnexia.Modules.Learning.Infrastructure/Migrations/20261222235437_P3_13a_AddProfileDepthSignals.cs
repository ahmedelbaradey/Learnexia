using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Learnexia.Modules.Learning.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class P3_13a_AddProfileDepthSignals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "MasteryTrajectory",
                schema: "learning",
                table: "StudentLearningProfiles",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PersistenceSignal",
                schema: "learning",
                table: "StudentLearningProfiles",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TimeOfDaySignal",
                schema: "learning",
                table: "StudentLearningProfiles",
                type: "jsonb",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MasteryTrajectory",
                schema: "learning",
                table: "StudentLearningProfiles");

            migrationBuilder.DropColumn(
                name: "PersistenceSignal",
                schema: "learning",
                table: "StudentLearningProfiles");

            migrationBuilder.DropColumn(
                name: "TimeOfDaySignal",
                schema: "learning",
                table: "StudentLearningProfiles");
        }
    }
}
