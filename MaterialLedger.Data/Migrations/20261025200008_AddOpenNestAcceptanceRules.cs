using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MaterialLedger.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddOpenNestAcceptanceRules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "OpenNestAcceptanceRules",
                schema: "material",
                columns: table => new
                {
                    OpenNestAcceptanceRuleId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ExternalKey = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedBy = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OpenNestAcceptanceRules", x => x.OpenNestAcceptanceRuleId);
                    table.ForeignKey(
                        name: "FK_OpenNestAcceptanceRules_AppUsers_UpdatedBy",
                        column: x => x.UpdatedBy,
                        principalSchema: "material",
                        principalTable: "AppUsers",
                        principalColumn: "AppUserId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "OpenNestAcceptanceEntries",
                schema: "material",
                columns: table => new
                {
                    OpenNestAcceptanceEntryId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    OpenNestAcceptanceRuleId = table.Column<long>(type: "bigint", nullable: false),
                    Rank = table.Column<int>(type: "int", nullable: false),
                    MaterialFamily = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                    Grade = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: true),
                    Finish = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: true),
                    MinThicknessIn = table.Column<decimal>(type: "decimal(9,4)", nullable: true),
                    MaxThicknessIn = table.Column<decimal>(type: "decimal(9,4)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OpenNestAcceptanceEntries", x => x.OpenNestAcceptanceEntryId);
                    table.CheckConstraint("CK_OpenNestAcceptanceEntry_Rank", "[Rank] >= 1");
                    table.CheckConstraint("CK_OpenNestAcceptanceEntry_ThicknessRange", "([MinThicknessIn] IS NULL OR [MinThicknessIn] > 0) AND ([MaxThicknessIn] IS NULL OR [MaxThicknessIn] > 0) AND ([MinThicknessIn] IS NULL OR [MaxThicknessIn] IS NULL OR [MinThicknessIn] <= [MaxThicknessIn])");
                    table.ForeignKey(
                        name: "FK_OpenNestAcceptanceEntries_OpenNestAcceptanceRules_OpenNestAcceptanceRuleId",
                        column: x => x.OpenNestAcceptanceRuleId,
                        principalSchema: "material",
                        principalTable: "OpenNestAcceptanceRules",
                        principalColumn: "OpenNestAcceptanceRuleId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_OpenNestAcceptanceEntries_OpenNestAcceptanceRuleId_Rank",
                schema: "material",
                table: "OpenNestAcceptanceEntries",
                columns: new[] { "OpenNestAcceptanceRuleId", "Rank" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OpenNestAcceptanceRules_ExternalKey",
                schema: "material",
                table: "OpenNestAcceptanceRules",
                column: "ExternalKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OpenNestAcceptanceRules_UpdatedBy",
                schema: "material",
                table: "OpenNestAcceptanceRules",
                column: "UpdatedBy");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OpenNestAcceptanceEntries",
                schema: "material");

            migrationBuilder.DropTable(
                name: "OpenNestAcceptanceRules",
                schema: "material");
        }
    }
}
