using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace KatalepsisFT.Orbit.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OrbitTaxLots : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "orbit_realised_gains",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    account_id = table.Column<int>(type: "integer", nullable: false),
                    asset = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    lot_id = table.Column<int>(type: "integer", nullable: true),
                    fill_id = table.Column<int>(type: "integer", nullable: false),
                    proposal_id = table.Column<int>(type: "integer", nullable: true),
                    quantity = table.Column<decimal>(type: "numeric(28,10)", precision: 28, scale: 10, nullable: false),
                    acquired_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    disposed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    proceeds_usd = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    cost_usd = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    gain_usd = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    long_term = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_orbit_realised_gains", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "orbit_tax_lots",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    account_id = table.Column<int>(type: "integer", nullable: false),
                    asset = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    acquired_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    quantity = table.Column<decimal>(type: "numeric(28,10)", precision: 28, scale: 10, nullable: false),
                    remaining_quantity = table.Column<decimal>(type: "numeric(28,10)", precision: 28, scale: 10, nullable: false),
                    cost_per_unit_usd = table.Column<decimal>(type: "numeric(28,10)", precision: 28, scale: 10, nullable: false),
                    fill_id = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_orbit_tax_lots", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "orbit_tax_profiles",
                columns: table => new
                {
                    account_id = table.Column<int>(type: "integer", nullable: false),
                    short_term_rate = table.Column<decimal>(type: "numeric(18,8)", precision: 18, scale: 8, nullable: false),
                    long_term_rate = table.Column<decimal>(type: "numeric(18,8)", precision: 18, scale: 8, nullable: false),
                    harvest_threshold_usd = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    last_fill_id = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_orbit_tax_profiles", x => x.account_id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_orbit_realised_gains_account_id_disposed_at",
                table: "orbit_realised_gains",
                columns: new[] { "account_id", "disposed_at" });

            migrationBuilder.CreateIndex(
                name: "ix_orbit_realised_gains_fill_id_lot_id",
                table: "orbit_realised_gains",
                columns: new[] { "fill_id", "lot_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_orbit_realised_gains_proposal_id",
                table: "orbit_realised_gains",
                column: "proposal_id");

            migrationBuilder.CreateIndex(
                name: "ix_orbit_tax_lots_account_id_asset",
                table: "orbit_tax_lots",
                columns: new[] { "account_id", "asset" });

            migrationBuilder.CreateIndex(
                name: "ix_orbit_tax_lots_fill_id",
                table: "orbit_tax_lots",
                column: "fill_id",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "orbit_realised_gains");

            migrationBuilder.DropTable(
                name: "orbit_tax_lots");

            migrationBuilder.DropTable(
                name: "orbit_tax_profiles");
        }
    }
}
