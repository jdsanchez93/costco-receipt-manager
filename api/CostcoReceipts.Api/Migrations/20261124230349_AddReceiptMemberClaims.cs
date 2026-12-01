using System;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CostcoReceipts.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddReceiptMemberClaims : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "receipt_member_claims",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    ReceiptId = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    ReceiptMemberId = table.Column<long>(type: "bigint", nullable: true),
                    ReceiptShareId = table.Column<long>(type: "bigint", nullable: true),
                    ClaimedByUserId = table.Column<string>(type: "varchar(128)", maxLength: 128, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    PlaceholderContactId = table.Column<long>(type: "bigint", nullable: true),
                    PlaceholderName = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    ClaimedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UnlinkedAt = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    DismissedAt = table.Column<DateTime>(type: "datetime(6)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_receipt_member_claims", x => x.Id);
                    table.ForeignKey(
                        name: "FK_receipt_member_claims_contacts_PlaceholderContactId",
                        column: x => x.PlaceholderContactId,
                        principalTable: "contacts",
                        principalColumn: "ContactId",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_receipt_member_claims_receipt_members_ReceiptMemberId",
                        column: x => x.ReceiptMemberId,
                        principalTable: "receipt_members",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_receipt_member_claims_receipt_shares_ReceiptShareId",
                        column: x => x.ReceiptShareId,
                        principalTable: "receipt_shares",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_receipt_member_claims_receipts_ReceiptId",
                        column: x => x.ReceiptId,
                        principalTable: "receipts",
                        principalColumn: "ReceiptId",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_receipt_member_claims_users_ClaimedByUserId",
                        column: x => x.ClaimedByUserId,
                        principalTable: "users",
                        principalColumn: "UserId",
                        onDelete: ReferentialAction.Restrict);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_receipt_member_claims_ClaimedByUserId",
                table: "receipt_member_claims",
                column: "ClaimedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_receipt_member_claims_PlaceholderContactId",
                table: "receipt_member_claims",
                column: "PlaceholderContactId");

            migrationBuilder.CreateIndex(
                name: "IX_receipt_member_claims_ReceiptId",
                table: "receipt_member_claims",
                column: "ReceiptId");

            migrationBuilder.CreateIndex(
                name: "IX_receipt_member_claims_ReceiptMemberId",
                table: "receipt_member_claims",
                column: "ReceiptMemberId");

            migrationBuilder.CreateIndex(
                name: "IX_receipt_member_claims_ReceiptShareId",
                table: "receipt_member_claims",
                column: "ReceiptShareId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "receipt_member_claims");
        }
    }
}
