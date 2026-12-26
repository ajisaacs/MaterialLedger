using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MaterialLedger.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddVendorContacts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "VendorContacts",
                schema: "material",
                columns: table => new
                {
                    VendorContactId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    VendorId = table.Column<long>(type: "bigint", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    Role = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Email = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: true),
                    Phone = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VendorContacts", x => x.VendorContactId);
                    table.CheckConstraint("CK_VendorContact_NotBlank", "LEN(LTRIM(RTRIM(CONCAT([Name], [Email], [Phone])))) > 0");
                    table.ForeignKey(
                        name: "FK_VendorContacts_Vendors_VendorId",
                        column: x => x.VendorId,
                        principalSchema: "material",
                        principalTable: "Vendors",
                        principalColumn: "VendorId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_VendorContacts_VendorId",
                schema: "material",
                table: "VendorContacts",
                column: "VendorId");

            // Carry each vendor's one contact over. The old columns keep their values for the previous build.
            migrationBuilder.Sql("""
                INSERT INTO [material].[VendorContacts] ([VendorId], [Name], [Email], [Phone], [CreatedAtUtc])
                SELECT [VendorId], [Name], [Email], [Phone], SYSUTCDATETIME()
                FROM (
                    SELECT [VendorId],
                        NULLIF(LTRIM(RTRIM([ContactName])), N'') AS [Name],
                        NULLIF(LTRIM(RTRIM([ContactEmail])), N'') AS [Email],
                        NULLIF(LTRIM(RTRIM([ContactPhone])), N'') AS [Phone]
                    FROM [material].[Vendors]
                ) AS [contacts]
                WHERE [Name] IS NOT NULL OR [Email] IS NOT NULL OR [Phone] IS NOT NULL
                ORDER BY [VendorId];
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Contacts added or changed since are lost; the old vendor columns still hold what they held before.
            migrationBuilder.DropTable(
                name: "VendorContacts",
                schema: "material");
        }
    }
}
