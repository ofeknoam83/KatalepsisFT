using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace KatalepsisFT.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Screening : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "sanctioned_addresses",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    list = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    currency = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    address = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    address_key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    entity_name = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    entity_id = table.Column<int>(type: "integer", nullable: false),
                    program = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    first_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sanctioned_addresses", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "sanctions_lists",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    name = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    loaded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    attempted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    error = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    addresses = table.Column<int>(type: "integer", nullable: false),
                    rechecked_through = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sanctions_lists", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "screening_checks",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    fund_id = table.Column<int>(type: "integer", nullable: false),
                    connection_id = table.Column<int>(type: "integer", nullable: true),
                    subject = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    kind = table.Column<int>(type: "integer", nullable: false),
                    network = table.Column<int>(type: "integer", nullable: false),
                    chain = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    reference = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    provider = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    is_sandbox = table.Column<bool>(type: "boolean", nullable: false),
                    state = table.Column<int>(type: "integer", nullable: false),
                    risk = table.Column<int>(type: "integer", nullable: true),
                    sanctioned = table.Column<bool>(type: "boolean", nullable: false),
                    summary = table.Column<string>(type: "character varying(600)", maxLength: 600, nullable: false),
                    detail_json = table.Column<string>(type: "text", nullable: true),
                    automatic = table.Column<bool>(type: "boolean", nullable: false),
                    requested_by = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    checked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    review = table.Column<int>(type: "integer", nullable: false),
                    assignee_user_id = table.Column<int>(type: "integer", nullable: true),
                    assignee_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    reviewed_by = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    reviewed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                    rescreen_since = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_screening_checks", x => x.id);
                    table.ForeignKey(
                        name: "fk_screening_checks_funds_fund_id",
                        column: x => x.fund_id,
                        principalTable: "funds",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_screening_checks_venue_connections_connection_id",
                        column: x => x.connection_id,
                        principalTable: "venue_connections",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "screening_actions",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    check_id = table.Column<long>(type: "bigint", nullable: false),
                    kind = table.Column<int>(type: "integer", nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    user_id = table.Column<int>(type: "integer", nullable: true),
                    user_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    note = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_screening_actions", x => x.id);
                    table.ForeignKey(
                        name: "fk_screening_actions_screening_checks_check_id",
                        column: x => x.check_id,
                        principalTable: "screening_checks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_sanctioned_addresses_address_key",
                table: "sanctioned_addresses",
                column: "address_key");

            migrationBuilder.CreateIndex(
                name: "ix_sanctioned_addresses_list_entity_id_currency_address_key",
                table: "sanctioned_addresses",
                columns: new[] { "list", "entity_id", "currency", "address_key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_sanctions_lists_name",
                table: "sanctions_lists",
                column: "name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_screening_actions_check_id",
                table: "screening_actions",
                column: "check_id");

            migrationBuilder.CreateIndex(
                name: "ix_screening_checks_connection_id",
                table: "screening_checks",
                column: "connection_id");

            migrationBuilder.CreateIndex(
                name: "ix_screening_checks_fund_id_requested_at",
                table: "screening_checks",
                columns: new[] { "fund_id", "requested_at" });

            migrationBuilder.CreateIndex(
                name: "ix_screening_checks_fund_id_state_review",
                table: "screening_checks",
                columns: new[] { "fund_id", "state", "review" });

            migrationBuilder.CreateIndex(
                name: "ix_screening_checks_one_automatic_per_connection",
                table: "screening_checks",
                column: "connection_id",
                unique: true,
                filter: "automatic");

            migrationBuilder.CreateIndex(
                name: "ix_screening_checks_rescreen_since",
                table: "screening_checks",
                column: "rescreen_since",
                filter: "rescreen_since IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "sanctioned_addresses");

            migrationBuilder.DropTable(
                name: "sanctions_lists");

            migrationBuilder.DropTable(
                name: "screening_actions");

            migrationBuilder.DropTable(
                name: "screening_checks");
        }
    }
}
