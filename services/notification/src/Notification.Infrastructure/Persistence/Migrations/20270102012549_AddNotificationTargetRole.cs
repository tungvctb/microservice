using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Notification.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddNotificationTargetRole : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "target_role",
                schema: "notification",
                table: "notifications",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            // Cảnh báo tồn kho thấp đã lưu từ trước cũng chỉ Manager thấy. Chạy lại nhiều lần không sao.
            migrationBuilder.Sql("""
                UPDATE notification.notifications
                SET target_role = 'Manager'
                WHERE recipient_id IS NULL
                  AND target_role IS NULL
                  AND metadata->>'event' = 'inventory.low_stock';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "target_role",
                schema: "notification",
                table: "notifications");
        }
    }
}
