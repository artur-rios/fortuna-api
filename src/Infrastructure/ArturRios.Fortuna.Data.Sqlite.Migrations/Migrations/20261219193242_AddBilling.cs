using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ArturRios.Fortuna.Data.Sqlite.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddBilling : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "email",
                table: "user",
                type: "TEXT",
                maxLength: 320,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "billing_event",
                columns: table => new
                {
                    id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    provider = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
                    provider_event_id = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    event_type = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    occurred_at = table.Column<long>(type: "INTEGER", nullable: false),
                    received_at = table.Column<long>(type: "INTEGER", nullable: false),
                    user_id = table.Column<long>(type: "INTEGER", nullable: true),
                    applied = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_billing_event", x => x.id);
                    table.ForeignKey(
                        name: "fk_billing_event_user_profiles_user_id",
                        column: x => x.user_id,
                        principalTable: "user",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "pluggy_item_deletion",
                columns: table => new
                {
                    id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    external_reference = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    requested_at = table.Column<long>(type: "INTEGER", nullable: false),
                    completed_at = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    attempts = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_pluggy_item_deletion", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "subscription",
                columns: table => new
                {
                    id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    user_id = table.Column<long>(type: "INTEGER", nullable: false),
                    source = table.Column<short>(type: "INTEGER", nullable: false),
                    plan = table.Column<short>(type: "INTEGER", nullable: false),
                    period = table.Column<short>(type: "INTEGER", nullable: true),
                    state = table.Column<short>(type: "INTEGER", nullable: false),
                    current_period_ends_at = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    cancels_at_period_end = table.Column<bool>(type: "INTEGER", nullable: false),
                    scheduled_plan = table.Column<short>(type: "INTEGER", nullable: true),
                    scheduled_period = table.Column<short>(type: "INTEGER", nullable: true),
                    scheduled_at = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    provider_subscription_id = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    provider_customer_id = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    ended_at = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    data_deletes_at = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    data_deleted_at = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    end_email_sent_at = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    warning_email_sent_at = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    last_event_at = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    updated_at = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_subscription", x => x.id);
                    table.ForeignKey(
                        name: "fk_subscription_user_profiles_user_id",
                        column: x => x.user_id,
                        principalTable: "user",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_billing_event_provider_provider_event_id",
                table: "billing_event",
                columns: new[] { "provider", "provider_event_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_billing_event_user_id",
                table: "billing_event",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ix_pluggy_item_deletion_completed_at",
                table: "pluggy_item_deletion",
                column: "completed_at");

            migrationBuilder.CreateIndex(
                name: "ix_subscription_provider_subscription_id",
                table: "subscription",
                column: "provider_subscription_id");

            migrationBuilder.CreateIndex(
                name: "ix_subscription_user_id",
                table: "subscription",
                column: "user_id",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "billing_event");

            migrationBuilder.DropTable(
                name: "pluggy_item_deletion");

            migrationBuilder.DropTable(
                name: "subscription");

            migrationBuilder.DropColumn(
                name: "email",
                table: "user");
        }
    }
}
