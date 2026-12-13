using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OhMyBot.Core.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddQQOfficialNotificationEndpoints : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "QqOfficialBotInstanceId",
                table: "NotificationSubscriptions",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "QqOfficialChatId",
                table: "NotificationSubscriptions",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "QqOfficialBotInstanceId",
                table: "NotificationSubscriptions");

            migrationBuilder.DropColumn(
                name: "QqOfficialChatId",
                table: "NotificationSubscriptions");
        }
    }
}
