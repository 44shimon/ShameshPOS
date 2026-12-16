using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ShmeshPOS.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddCardTransactions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "card_transaction_id",
                table: "refunds",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "card_transaction_id",
                table: "payments",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "card_transaction_id",
                table: "customer_transactions",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "card_transactions",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    kind = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    status = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    amount = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: false),
                    approved_amount = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: true),
                    invoice = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    ref_num = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    auth_code = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    card_type = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    masked_card = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    entry_method = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    batch = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    message = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    details = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    original_id = table.Column<long>(type: "bigint", nullable: true),
                    voided_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    is_simulated = table.Column<bool>(type: "boolean", nullable: false),
                    terminal_name = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    user_id = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    completed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    reviewed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    reviewed_by_id = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_card_transactions", x => x.id);
                    table.CheckConstraint("ck_card_transactions_amount_positive", "amount > 0");
                    table.CheckConstraint("ck_card_transactions_approved_amount", "approved_amount IS NULL OR (approved_amount > 0 AND approved_amount <= amount)");
                    table.ForeignKey(
                        name: "fk_card_transactions_card_transactions_original_id",
                        column: x => x.original_id,
                        principalTable: "card_transactions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_card_transactions_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_refunds_card_transaction_id",
                table: "refunds",
                column: "card_transaction_id",
                unique: true,
                filter: "card_transaction_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_payments_card_transaction_id",
                table: "payments",
                column: "card_transaction_id",
                unique: true,
                filter: "card_transaction_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_customer_transactions_card_transaction_id",
                table: "customer_transactions",
                column: "card_transaction_id",
                unique: true,
                filter: "card_transaction_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_card_transactions_created_at",
                table: "card_transactions",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "ix_card_transactions_invoice",
                table: "card_transactions",
                column: "invoice",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_card_transactions_original_id",
                table: "card_transactions",
                column: "original_id");

            migrationBuilder.CreateIndex(
                name: "ix_card_transactions_status_kind",
                table: "card_transactions",
                columns: new[] { "status", "kind" });

            migrationBuilder.CreateIndex(
                name: "ix_card_transactions_user_id",
                table: "card_transactions",
                column: "user_id");

            migrationBuilder.AddForeignKey(
                name: "fk_customer_transactions_card_transactions_card_transaction_id",
                table: "customer_transactions",
                column: "card_transaction_id",
                principalTable: "card_transactions",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_payments_card_transactions_card_transaction_id",
                table: "payments",
                column: "card_transaction_id",
                principalTable: "card_transactions",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_refunds_card_transactions_card_transaction_id",
                table: "refunds",
                column: "card_transaction_id",
                principalTable: "card_transactions",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_customer_transactions_card_transactions_card_transaction_id",
                table: "customer_transactions");

            migrationBuilder.DropForeignKey(
                name: "fk_payments_card_transactions_card_transaction_id",
                table: "payments");

            migrationBuilder.DropForeignKey(
                name: "fk_refunds_card_transactions_card_transaction_id",
                table: "refunds");

            migrationBuilder.DropTable(
                name: "card_transactions");

            migrationBuilder.DropIndex(
                name: "ix_refunds_card_transaction_id",
                table: "refunds");

            migrationBuilder.DropIndex(
                name: "ix_payments_card_transaction_id",
                table: "payments");

            migrationBuilder.DropIndex(
                name: "ix_customer_transactions_card_transaction_id",
                table: "customer_transactions");

            migrationBuilder.DropColumn(
                name: "card_transaction_id",
                table: "refunds");

            migrationBuilder.DropColumn(
                name: "card_transaction_id",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "card_transaction_id",
                table: "customer_transactions");
        }
    }
}
