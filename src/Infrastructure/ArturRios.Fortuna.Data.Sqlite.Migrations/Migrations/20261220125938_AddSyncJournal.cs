using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ArturRios.Fortuna.Data.Sqlite.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddSyncJournal : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "replay_receipt",
                columns: table => new
                {
                    id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    user_id = table.Column<long>(type: "INTEGER", nullable: false),
                    replay_id = table.Column<string>(type: "TEXT", maxLength: 36, nullable: false),
                    status = table.Column<int>(type: "INTEGER", nullable: true),
                    headers_json = table.Column<string>(type: "TEXT", nullable: true),
                    body = table.Column<byte[]>(type: "bytea", nullable: true),
                    created_at = table.Column<long>(type: "INTEGER", nullable: false),
                    completed_at = table.Column<DateTimeOffset>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_replay_receipt", x => x.id);
                    table.ForeignKey(
                        name: "fk_replay_receipt_user_profiles_user_id",
                        column: x => x.user_id,
                        principalTable: "user",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "sync_account",
                columns: table => new
                {
                    id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    user_id = table.Column<long>(type: "INTEGER", nullable: true),
                    last_sequence = table.Column<long>(type: "INTEGER", nullable: false),
                    removed_through = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sync_account", x => x.id);
                    table.ForeignKey(
                        name: "fk_sync_account_user_profiles_user_id",
                        column: x => x.user_id,
                        principalTable: "user",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "sync_change",
                columns: table => new
                {
                    id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    user_id = table.Column<long>(type: "INTEGER", nullable: true),
                    resource = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
                    public_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    sequence = table.Column<long>(type: "INTEGER", nullable: false),
                    kind = table.Column<short>(type: "INTEGER", nullable: false),
                    replay_id = table.Column<string>(type: "TEXT", maxLength: 36, nullable: true),
                    changed_at = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sync_change", x => x.id);
                    table.ForeignKey(
                        name: "fk_sync_change_user_profiles_user_id",
                        column: x => x.user_id,
                        principalTable: "user",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "sync_superseded",
                columns: table => new
                {
                    id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    user_id = table.Column<long>(type: "INTEGER", nullable: false),
                    replay_id = table.Column<string>(type: "TEXT", maxLength: 36, nullable: false),
                    device_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    server_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    created_at = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sync_superseded", x => x.id);
                    table.ForeignKey(
                        name: "fk_sync_superseded_user_profiles_user_id",
                        column: x => x.user_id,
                        principalTable: "user",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            // The exchange-rate counter: the one account row with no user.
            migrationBuilder.InsertData(
                table: "sync_account",
                columns: new[] { "user_id", "last_sequence", "removed_through" },
                values: new object[] { null, 0L, 0L });

            migrationBuilder.CreateIndex(
                name: "ix_replay_receipt_created_at",
                table: "replay_receipt",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "ix_replay_receipt_user_id_replay_id",
                table: "replay_receipt",
                columns: new[] { "user_id", "replay_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_sync_account_user_id",
                table: "sync_account",
                column: "user_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_sync_change_kind_changed_at",
                table: "sync_change",
                columns: new[] { "kind", "changed_at" });

            migrationBuilder.CreateIndex(
                name: "ix_sync_change_user_id_replay_id",
                table: "sync_change",
                columns: new[] { "user_id", "replay_id" });

            migrationBuilder.CreateIndex(
                name: "ix_sync_change_user_id_sequence",
                table: "sync_change",
                columns: new[] { "user_id", "sequence" });

            migrationBuilder.CreateIndex(
                name: "ux_sync_change_record",
                table: "sync_change",
                columns: new[] { "user_id", "resource", "public_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_sync_superseded_created_at",
                table: "sync_superseded",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "ix_sync_superseded_user_id_replay_id_device_id",
                table: "sync_superseded",
                columns: new[] { "user_id", "replay_id", "device_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "replay_receipt");

            migrationBuilder.DropTable(
                name: "sync_account");

            migrationBuilder.DropTable(
                name: "sync_change");

            migrationBuilder.DropTable(
                name: "sync_superseded");
        }
    }
}
