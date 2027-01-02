using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Payment.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RefundDue : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "approved_at_utc",
                schema: "payment",
                table: "refunds",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "approved_by",
                schema: "payment",
                table: "refunds",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "approved_by_email",
                schema: "payment",
                table: "refunds",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "completed_at_utc",
                schema: "payment",
                table: "refunds",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "failure_reason",
                schema: "payment",
                table: "refunds",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "idempotency_key",
                schema: "payment",
                table: "refunds",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "last_attempt_at_utc",
                schema: "payment",
                table: "refunds",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "note",
                schema: "payment",
                table: "refunds",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "source",
                schema: "payment",
                table: "refunds",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Manual");

            migrationBuilder.AddColumn<string>(
                name: "status",
                schema: "payment",
                table: "refunds",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Succeeded");

            migrationBuilder.AddColumn<string>(
                name: "order_number",
                schema: "payment",
                table: "payments",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "cancelled_orders",
                schema: "payment",
                columns: table => new
                {
                    order_id = table.Column<Guid>(type: "uuid", nullable: false),
                    order_number = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    reason = table.Column<string>(type: "character varying(600)", maxLength: 600, nullable: false),
                    cancelled_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_cancelled_orders", x => x.order_id);
                });

            migrationBuilder.CreateIndex(
                name: "ux_refunds_payment_order_cancelled",
                schema: "payment",
                table: "refunds",
                column: "payment_id",
                unique: true,
                filter: "source = 'OrderCancelled'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "cancelled_orders",
                schema: "payment");

            migrationBuilder.DropIndex(
                name: "ux_refunds_payment_order_cancelled",
                schema: "payment",
                table: "refunds");

            migrationBuilder.DropColumn(
                name: "approved_at_utc",
                schema: "payment",
                table: "refunds");

            migrationBuilder.DropColumn(
                name: "approved_by",
                schema: "payment",
                table: "refunds");

            migrationBuilder.DropColumn(
                name: "approved_by_email",
                schema: "payment",
                table: "refunds");

            migrationBuilder.DropColumn(
                name: "completed_at_utc",
                schema: "payment",
                table: "refunds");

            migrationBuilder.DropColumn(
                name: "failure_reason",
                schema: "payment",
                table: "refunds");

            migrationBuilder.DropColumn(
                name: "idempotency_key",
                schema: "payment",
                table: "refunds");

            migrationBuilder.DropColumn(
                name: "last_attempt_at_utc",
                schema: "payment",
                table: "refunds");

            migrationBuilder.DropColumn(
                name: "note",
                schema: "payment",
                table: "refunds");

            migrationBuilder.DropColumn(
                name: "source",
                schema: "payment",
                table: "refunds");

            migrationBuilder.DropColumn(
                name: "status",
                schema: "payment",
                table: "refunds");

            migrationBuilder.DropColumn(
                name: "order_number",
                schema: "payment",
                table: "payments");
        }
    }
}
