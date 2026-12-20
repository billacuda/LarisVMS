using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LarisVMS.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class UniquePersonNames : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Existing duplicate names: the person with the most faces and reference faces
            // (then the oldest) keeps the name; the others become "Name (2)", "Name (3)", ...
            migrationBuilder.Sql("""
                WITH counted AS (
                    SELECT p.Id, p.Name, p.CreatedAt,
                        (SELECT COUNT(*) FROM Faces f WHERE f.PersonId = p.Id)
                        + (SELECT COUNT(*) FROM PersonReferenceFaces r WHERE r.PersonId = p.Id) AS Seen
                    FROM People p
                    WHERE p.Name IS NOT NULL),
                ranked AS (
                    SELECT Id, Name, ROW_NUMBER() OVER (
                        PARTITION BY LOWER(RTRIM(Name)) ORDER BY Seen DESC, CreatedAt, Id) AS Rn
                    FROM counted)
                UPDATE p
                SET Name = LEFT(RTRIM(p.Name), 94) + N' (' + CAST(ranked.Rn AS nvarchar(10)) + N')'
                FROM People p
                JOIN ranked ON ranked.Id = p.Id
                WHERE ranked.Rn > 1;
                """);

            migrationBuilder.DropIndex(
                name: "IX_People_Name",
                table: "People");

            migrationBuilder.CreateIndex(
                name: "IX_People_Name",
                table: "People",
                column: "Name",
                unique: true,
                filter: "[Name] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_People_Name",
                table: "People");

            migrationBuilder.CreateIndex(
                name: "IX_People_Name",
                table: "People",
                column: "Name");
        }
    }
}
