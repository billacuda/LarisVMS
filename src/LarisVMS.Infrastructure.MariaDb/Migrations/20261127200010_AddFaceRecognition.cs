using System;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LarisVMS.Infrastructure.MariaDb.Migrations
{
    /// <inheritdoc />
    public partial class AddFaceRecognition : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "People",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "char(36)", nullable: false, collation: "ascii_general_ci"),
                    CentroidEmbedding = table.Column<byte[]>(type: "longblob", nullable: true),
                    CoverFaceId = table.Column<long>(type: "bigint", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    CreatedBy = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: true, collation: "utf8mb4_uca1400_as_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    EmbeddingModel = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: true, collation: "utf8mb4_uca1400_as_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    IsHidden = table.Column<bool>(type: "tinyint(1)", nullable: false),
                    IsMerged = table.Column<bool>(type: "tinyint(1)", nullable: false),
                    Name = table.Column<string>(type: "varchar(100)", maxLength: 100, nullable: true, collation: "utf8mb4_uca1400_as_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    UpdatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_People", x => x.Id);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_uca1400_as_ci");

            migrationBuilder.CreateTable(
                name: "FaceHeatDirtyHours",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    CameraId = table.Column<Guid>(type: "char(36)", nullable: false, collation: "ascii_general_ci"),
                    HourUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FaceHeatDirtyHours", x => x.Id);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_uca1400_as_ci");

            migrationBuilder.CreateTable(
                name: "PersonActivityHourly",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    CameraId = table.Column<Guid>(type: "char(36)", nullable: false, collation: "ascii_general_ci"),
                    Cells = table.Column<byte[]>(type: "longblob", nullable: false),
                    Cols = table.Column<int>(type: "int", nullable: false),
                    Count = table.Column<int>(type: "int", nullable: false),
                    HourUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    PersonId = table.Column<Guid>(type: "char(36)", nullable: false, collation: "ascii_general_ci"),
                    Rows = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PersonActivityHourly", x => x.Id);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_uca1400_as_ci");

            migrationBuilder.CreateTable(
                name: "PersonMergeRedirects",
                columns: table => new
                {
                    OldPersonId = table.Column<Guid>(type: "char(36)", nullable: false, collation: "ascii_general_ci"),
                    MergedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    NewPersonId = table.Column<Guid>(type: "char(36)", nullable: false, collation: "ascii_general_ci")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PersonMergeRedirects", x => x.OldPersonId);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_uca1400_as_ci");

            migrationBuilder.CreateTable(
                name: "AlertRulePeople",
                columns: table => new
                {
                    AlertRuleId = table.Column<Guid>(type: "char(36)", nullable: false, collation: "ascii_general_ci"),
                    PersonId = table.Column<Guid>(type: "char(36)", nullable: false, collation: "ascii_general_ci")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AlertRulePeople", x => new { x.AlertRuleId, x.PersonId });
                    table.ForeignKey(
                        name: "FK_AlertRulePeople_AlertRules_AlertRuleId",
                        column: x => x.AlertRuleId,
                        principalTable: "AlertRules",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AlertRulePeople_People_PersonId",
                        column: x => x.PersonId,
                        principalTable: "People",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_uca1400_as_ci");

            migrationBuilder.CreateTable(
                name: "Faces",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    AssignedBy = table.Column<int>(type: "int", nullable: false),
                    AtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    BoxH = table.Column<double>(type: "double", nullable: false),
                    BoxW = table.Column<double>(type: "double", nullable: false),
                    BoxX = table.Column<double>(type: "double", nullable: false),
                    BoxY = table.Column<double>(type: "double", nullable: false),
                    CameraId = table.Column<Guid>(type: "char(36)", nullable: false, collation: "ascii_general_ci"),
                    Clustered = table.Column<bool>(type: "tinyint(1)", nullable: false),
                    DetectedObjectId = table.Column<long>(type: "bigint", nullable: true),
                    DetectorScore = table.Column<double>(type: "double", nullable: false),
                    Embedding = table.Column<byte[]>(type: "longblob", nullable: true),
                    EmbeddingModel = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: true, collation: "utf8mb4_uca1400_as_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    KeepUntilUtc = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    Looks = table.Column<int>(type: "int", nullable: false),
                    MatchScore = table.Column<double>(type: "double", nullable: true),
                    MotionSpanId = table.Column<long>(type: "bigint", nullable: true),
                    PersonId = table.Column<Guid>(type: "char(36)", nullable: true, collation: "ascii_general_ci"),
                    Quality = table.Column<double>(type: "double", nullable: false),
                    Thumbnail = table.Column<byte[]>(type: "longblob", nullable: true),
                    UnknownConfirmed = table.Column<bool>(type: "tinyint(1)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Faces", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Faces_DetectedObjects_DetectedObjectId",
                        column: x => x.DetectedObjectId,
                        principalTable: "DetectedObjects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_Faces_People_PersonId",
                        column: x => x.PersonId,
                        principalTable: "People",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_uca1400_as_ci");

            migrationBuilder.CreateTable(
                name: "PersonReferenceFaces",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    AddedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    Embedding = table.Column<byte[]>(type: "longblob", nullable: false),
                    EmbeddingModel = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false, collation: "utf8mb4_uca1400_as_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    PersonId = table.Column<Guid>(type: "char(36)", nullable: false, collation: "ascii_general_ci"),
                    Quality = table.Column<double>(type: "double", nullable: false),
                    SourceFaceId = table.Column<long>(type: "bigint", nullable: true),
                    Thumbnail = table.Column<byte[]>(type: "longblob", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PersonReferenceFaces", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PersonReferenceFaces_People_PersonId",
                        column: x => x.PersonId,
                        principalTable: "People",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_uca1400_as_ci");

            migrationBuilder.CreateIndex(
                name: "IX_People_Name",
                table: "People",
                column: "Name");

            migrationBuilder.CreateIndex(
                name: "IX_FaceHeatDirtyHours_CameraId_HourUtc",
                table: "FaceHeatDirtyHours",
                columns: new[] { "CameraId", "HourUtc" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PersonActivityHourly_HourUtc",
                table: "PersonActivityHourly",
                column: "HourUtc");

            migrationBuilder.CreateIndex(
                name: "IX_PersonActivityHourly_CameraId_HourUtc_PersonId",
                table: "PersonActivityHourly",
                columns: new[] { "CameraId", "HourUtc", "PersonId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PersonActivityHourly_PersonId_HourUtc",
                table: "PersonActivityHourly",
                columns: new[] { "PersonId", "HourUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_PersonMergeRedirects_NewPersonId",
                table: "PersonMergeRedirects",
                column: "NewPersonId");

            migrationBuilder.CreateIndex(
                name: "IX_AlertRulePeople_PersonId",
                table: "AlertRulePeople",
                column: "PersonId");

            migrationBuilder.CreateIndex(
                name: "IX_Faces_Clustered",
                table: "Faces",
                column: "Clustered");

            migrationBuilder.CreateIndex(
                name: "IX_Faces_DetectedObjectId",
                table: "Faces",
                column: "DetectedObjectId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Faces_KeepUntilUtc",
                table: "Faces",
                column: "KeepUntilUtc");

            migrationBuilder.CreateIndex(
                name: "IX_Faces_MotionSpanId",
                table: "Faces",
                column: "MotionSpanId");

            migrationBuilder.CreateIndex(
                name: "IX_Faces_CameraId_AtUtc",
                table: "Faces",
                columns: new[] { "CameraId", "AtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_Faces_PersonId_AtUtc",
                table: "Faces",
                columns: new[] { "PersonId", "AtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_PersonReferenceFaces_PersonId",
                table: "PersonReferenceFaces",
                column: "PersonId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PersonReferenceFaces");

            migrationBuilder.DropTable(
                name: "Faces");

            migrationBuilder.DropTable(
                name: "AlertRulePeople");

            migrationBuilder.DropTable(
                name: "PersonMergeRedirects");

            migrationBuilder.DropTable(
                name: "PersonActivityHourly");

            migrationBuilder.DropTable(
                name: "FaceHeatDirtyHours");

            migrationBuilder.DropTable(
                name: "People");
        }
    }
}
