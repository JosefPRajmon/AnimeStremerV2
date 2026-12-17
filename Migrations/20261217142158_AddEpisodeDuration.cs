using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AnimePlayerV2.Migrations
{
    /// <inheritdoc />
    public partial class AddEpisodeDuration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "Duration",
                table: "Episodes",
                type: "float",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Duration",
                table: "Episodes");
        }
    }
}
