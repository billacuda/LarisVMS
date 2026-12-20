using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LarisVMS.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class KeepPersonPaths : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PersonPaths",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    FaceId = table.Column<long>(type: "bigint", nullable: false),
                    CameraId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PersonId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Path = table.Column<string>(type: "nvarchar(max)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PersonPaths", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PersonPaths_AtUtc",
                table: "PersonPaths",
                column: "AtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_PersonPaths_CameraId_PersonId_AtUtc",
                table: "PersonPaths",
                columns: new[] { "CameraId", "PersonId", "AtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_PersonPaths_FaceId",
                table: "PersonPaths",
                column: "FaceId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PersonPaths_PersonId",
                table: "PersonPaths",
                column: "PersonId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PersonPaths");
        }
    }
}
