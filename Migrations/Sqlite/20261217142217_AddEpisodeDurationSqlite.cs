using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AnimePlayerV2.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class AddEpisodeDurationSqlite : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "Duration",
                table: "Episodes",
                type: "REAL",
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
