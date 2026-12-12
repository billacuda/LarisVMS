using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LarisVMS.Infrastructure.Migrations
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
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CentroidEmbedding = table.Column<byte[]>(type: "varbinary(max)", nullable: true),
                    CoverFaceId = table.Column<long>(type: "bigint", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CreatedBy = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    EmbeddingModel = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    IsHidden = table.Column<bool>(type: "bit", nullable: false),
                    IsMerged = table.Column<bool>(type: "bit", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_People", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "FaceHeatDirtyHours",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    CameraId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    HourUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FaceHeatDirtyHours", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PersonActivityHourly",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    CameraId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Cells = table.Column<byte[]>(type: "varbinary(max)", nullable: false),
                    Cols = table.Column<int>(type: "int", nullable: false),
                    Count = table.Column<int>(type: "int", nullable: false),
                    HourUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    PersonId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Rows = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PersonActivityHourly", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PersonMergeRedirects",
                columns: table => new
                {
                    OldPersonId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    MergedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    NewPersonId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PersonMergeRedirects", x => x.OldPersonId);
                });

            migrationBuilder.CreateTable(
                name: "AlertRulePeople",
                columns: table => new
                {
                    AlertRuleId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PersonId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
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
                });

            migrationBuilder.CreateTable(
                name: "Faces",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    AssignedBy = table.Column<int>(type: "int", nullable: false),
                    AtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    BoxH = table.Column<double>(type: "float", nullable: false),
                    BoxW = table.Column<double>(type: "float", nullable: false),
                    BoxX = table.Column<double>(type: "float", nullable: false),
                    BoxY = table.Column<double>(type: "float", nullable: false),
                    CameraId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Clustered = table.Column<bool>(type: "bit", nullable: false),
                    DetectedObjectId = table.Column<long>(type: "bigint", nullable: true),
                    DetectorScore = table.Column<double>(type: "float", nullable: false),
                    Embedding = table.Column<byte[]>(type: "varbinary(max)", nullable: true),
                    EmbeddingModel = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    KeepUntilUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    Looks = table.Column<int>(type: "int", nullable: false),
                    MatchScore = table.Column<double>(type: "float", nullable: true),
                    MotionSpanId = table.Column<long>(type: "bigint", nullable: true),
                    PersonId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Quality = table.Column<double>(type: "float", nullable: false),
                    Thumbnail = table.Column<byte[]>(type: "varbinary(max)", nullable: true),
                    UnknownConfirmed = table.Column<bool>(type: "bit", nullable: false)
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
                });

            migrationBuilder.CreateTable(
                name: "PersonReferenceFaces",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    AddedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Embedding = table.Column<byte[]>(type: "varbinary(max)", nullable: false),
                    EmbeddingModel = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    PersonId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Quality = table.Column<double>(type: "float", nullable: false),
                    SourceFaceId = table.Column<long>(type: "bigint", nullable: true),
                    Thumbnail = table.Column<byte[]>(type: "varbinary(max)", nullable: true)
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
                });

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
                unique: true,
                filter: "[DetectedObjectId] IS NOT NULL");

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
