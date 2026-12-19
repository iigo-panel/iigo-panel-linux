using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IIGO.Linux.Sites.Migrations
{
    /// <inheritdoc />
    public partial class LinuxBackends : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "LinuxBackend",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    SettingsJson = table.Column<string>(type: "TEXT", nullable: false),
                    Created = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Updated = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LinuxBackend", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "LinuxBackendEvent",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    BackendName = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    Details = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    Time = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LinuxBackendEvent", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_LinuxBackend_Name",
                table: "LinuxBackend",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LinuxBackendEvent_BackendName_Time",
                table: "LinuxBackendEvent",
                columns: new[] { "BackendName", "Time" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "LinuxBackend");

            migrationBuilder.DropTable(
                name: "LinuxBackendEvent");
        }
    }
}
