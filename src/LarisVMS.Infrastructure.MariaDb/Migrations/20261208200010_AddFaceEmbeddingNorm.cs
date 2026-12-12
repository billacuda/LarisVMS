using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LarisVMS.Infrastructure.MariaDb.Migrations
{
    /// <summary>Faces: the embedding's length before normalizing (to tell real faces from backs of
    /// heads), and Faces.Confidence raised from the old default 0.5 to 0.75 where it was left there.</summary>
    public partial class AddFaceEmbeddingNorm : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<float>(
                name: "EmbeddingNorm",
                table: "Faces",
                type: "float",
                nullable: true);

            // The settings page saves every value, so the old default sits in the table and a new
            // default alone would change nothing. A value someone chose on purpose stays.
            migrationBuilder.Sql("UPDATE Settings SET Value = '0.75' WHERE `Key` = 'Faces.Confidence' AND Value = '0.5'");
            migrationBuilder.Sql("UPDATE SettingOverrides SET Value = '0.75' WHERE `Key` = 'Faces.Confidence' AND Value = '0.5'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EmbeddingNorm",
                table: "Faces");
        }
    }
}
