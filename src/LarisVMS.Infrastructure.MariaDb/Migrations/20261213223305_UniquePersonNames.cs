using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LarisVMS.Infrastructure.MariaDb.Migrations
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
                UPDATE `People` p
                JOIN (
                    SELECT c.`Id`, ROW_NUMBER() OVER (
                        PARTITION BY LOWER(TRIM(TRAILING ' ' FROM c.`Name`))
                        ORDER BY c.`Seen` DESC, c.`CreatedAt`, c.`Id`) AS `Rn`
                    FROM (
                        SELECT p2.`Id`, p2.`Name`, p2.`CreatedAt`,
                            (SELECT COUNT(*) FROM `Faces` f WHERE f.`PersonId` = p2.`Id`)
                            + (SELECT COUNT(*) FROM `PersonReferenceFaces` r WHERE r.`PersonId` = p2.`Id`) AS `Seen`
                        FROM `People` p2
                        WHERE p2.`Name` IS NOT NULL) c
                ) ranked ON ranked.`Id` = p.`Id`
                SET p.`Name` = CONCAT(LEFT(TRIM(TRAILING ' ' FROM p.`Name`), 94), ' (', ranked.`Rn`, ')')
                WHERE ranked.`Rn` > 1;
                """);

            migrationBuilder.DropIndex(
                name: "IX_People_Name",
                table: "People");

            migrationBuilder.CreateIndex(
                name: "IX_People_Name",
                table: "People",
                column: "Name",
                unique: true);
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
