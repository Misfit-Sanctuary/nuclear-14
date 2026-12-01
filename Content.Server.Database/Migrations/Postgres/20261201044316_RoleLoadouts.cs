using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Content.Server.Database.Migrations.Postgres
{
    /// <inheritdoc />
    public partial class RoleLoadouts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_loadout_profile_id_loadout_name",
                table: "loadout");

            migrationBuilder.AddColumn<string>(
                name: "job",
                table: "loadout",
                type: "text",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_loadout_profile_id_loadout_name_job",
                table: "loadout",
                columns: new[] { "profile_id", "loadout_name", "job" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_loadout_profile_id_loadout_name_job",
                table: "loadout");

            migrationBuilder.DropColumn(
                name: "job",
                table: "loadout");

            migrationBuilder.CreateIndex(
                name: "IX_loadout_profile_id_loadout_name",
                table: "loadout",
                columns: new[] { "profile_id", "loadout_name" },
                unique: true);
        }
    }
}
