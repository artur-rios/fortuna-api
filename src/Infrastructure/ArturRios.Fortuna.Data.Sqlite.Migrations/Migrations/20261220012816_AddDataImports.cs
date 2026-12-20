using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ArturRios.Fortuna.Data.Sqlite.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddDataImports : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "data_import",
                columns: table => new
                {
                    id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    public_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    user_id = table.Column<long>(type: "INTEGER", nullable: false),
                    background_job_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    mode = table.Column<short>(type: "INTEGER", nullable: false),
                    billed = table.Column<bool>(type: "INTEGER", nullable: false),
                    status = table.Column<short>(type: "INTEGER", nullable: false),
                    storage_key = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    counts_json = table.Column<string>(type: "TEXT", nullable: true),
                    reason = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    attempts = table.Column<int>(type: "INTEGER", nullable: false),
                    created_at = table.Column<long>(type: "INTEGER", nullable: false),
                    updated_at = table.Column<long>(type: "INTEGER", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_data_import", x => x.id);
                    table.CheckConstraint("ck_data_import_attempts", "attempts >= 0");
                    table.CheckConstraint("ck_data_import_mode", "mode BETWEEN 1 AND 2");
                    table.CheckConstraint("ck_data_import_status", "status BETWEEN 1 AND 4");
                    table.ForeignKey(
                        name: "fk_data_import_background_job_background_job_id",
                        column: x => x.background_job_id,
                        principalTable: "background_job",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_data_import_user_profiles_user_id",
                        column: x => x.user_id,
                        principalTable: "user",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_data_import_background_job_id",
                table: "data_import",
                column: "background_job_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_data_import_public_id",
                table: "data_import",
                column: "public_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_data_import_user_id_created_at",
                table: "data_import",
                columns: new[] { "user_id", "created_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "data_import");
        }
    }
}
