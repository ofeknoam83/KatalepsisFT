using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace KatalepsisFT.Orbit.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialOrbitSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "orbit_approvals",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    subject = table.Column<byte>(type: "smallint", nullable: false),
                    subject_id = table.Column<int>(type: "integer", nullable: false),
                    user_id = table.Column<int>(type: "integer", nullable: false),
                    user_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    decision = table.Column<byte>(type: "smallint", nullable: false),
                    comment = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_orbit_approvals", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "orbit_audit_events",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    subject_type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    subject_id = table.Column<int>(type: "integer", nullable: false),
                    user_id = table.Column<int>(type: "integer", nullable: false),
                    payload_json = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_orbit_audit_events", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "orbit_backtest_runs",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    model_version_id = table.Column<int>(type: "integer", nullable: false),
                    status = table.Column<byte>(type: "smallint", nullable: false),
                    request_json = table.Column<string>(type: "text", nullable: false),
                    result_json = table.Column<string>(type: "text", nullable: true),
                    artifact_key = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    engine_version = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    is_approximate = table.Column<bool>(type: "boolean", nullable: false),
                    error = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by_user_id = table.Column<int>(type: "integer", nullable: false),
                    started_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    finished_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_orbit_backtest_runs", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "orbit_firms",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    legal_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    crd_number = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    status = table.Column<byte>(type: "smallint", nullable: false),
                    contact_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    contact_email = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    platform_fee_bps = table.Column<decimal>(type: "numeric(18,8)", precision: 18, scale: 8, nullable: false),
                    policy_json = table.Column<string>(type: "text", nullable: false),
                    is_demo = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by_user_id = table.Column<int>(type: "integer", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_orbit_firms", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "orbit_halts",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    scope = table.Column<byte>(type: "smallint", nullable: false),
                    account_id = table.Column<int>(type: "integer", nullable: true),
                    reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by_user_id = table.Column<int>(type: "integer", nullable: false),
                    released_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    released_by_user_id = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_orbit_halts", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "orbit_models",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    kind = table.Column<byte>(type: "smallint", nullable: false),
                    description = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    is_system = table.Column<bool>(type: "boolean", nullable: false),
                    current_version_id = table.Column<int>(type: "integer", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by_user_id = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_orbit_models", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "orbit_paper_holdings",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    account_id = table.Column<int>(type: "integer", nullable: false),
                    instrument = table.Column<byte>(type: "smallint", nullable: false),
                    symbol = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    quantity = table.Column<decimal>(type: "numeric(28,10)", precision: 28, scale: 10, nullable: false),
                    average_cost = table.Column<decimal>(type: "numeric(28,10)", precision: 28, scale: 10, nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_orbit_paper_holdings", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "orbit_position_snapshots",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    account_id = table.Column<int>(type: "integer", nullable: false),
                    as_of = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    nav_usd = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    holdings_json = table.Column<string>(type: "text", nullable: false),
                    source = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_orbit_position_snapshots", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "orbit_worker_heartbeats",
                columns: table => new
                {
                    worker = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    instance = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    version = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    started_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    last_seen_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_orbit_worker_heartbeats", x => x.worker);
                });

            migrationBuilder.CreateTable(
                name: "orbit_accounts",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    firm_id = table.Column<int>(type: "integer", nullable: false),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    account_type = table.Column<byte>(type: "smallint", nullable: false),
                    custodian = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    stage = table.Column<byte>(type: "smallint", nullable: false),
                    mode = table.Column<byte>(type: "smallint", nullable: false),
                    is_demo = table.Column<bool>(type: "boolean", nullable: false),
                    derivatives_allowed = table.Column<bool>(type: "boolean", nullable: false),
                    options_allowed = table.Column<bool>(type: "boolean", nullable: false),
                    restrictions_json = table.Column<string>(type: "text", nullable: false),
                    cash_asset = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    max_order_usd = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    max_daily_notional_usd = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    is_halted = table.Column<bool>(type: "boolean", nullable: false),
                    halt_reason = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by_user_id = table.Column<int>(type: "integer", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_orbit_accounts", x => x.id);
                    table.ForeignKey(
                        name: "fk_orbit_accounts_firms_firm_id",
                        column: x => x.firm_id,
                        principalTable: "orbit_firms",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "orbit_model_versions",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    model_id = table.Column<int>(type: "integer", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    status = table.Column<byte>(type: "smallint", nullable: false),
                    definition_json = table.Column<string>(type: "text", nullable: false),
                    definition_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    change_note = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by_user_id = table.Column<int>(type: "integer", nullable: false),
                    approved_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_orbit_model_versions", x => x.id);
                    table.ForeignKey(
                        name: "fk_orbit_model_versions_orbit_models_model_id",
                        column: x => x.model_id,
                        principalTable: "orbit_models",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "orbit_account_wallets",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    account_id = table.Column<int>(type: "integer", nullable: false),
                    wallet_id = table.Column<int>(type: "integer", nullable: false),
                    market_code = table.Column<int>(type: "integer", nullable: false),
                    wallet_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    role = table.Column<byte>(type: "smallint", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    linked_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    linked_by_user_id = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_orbit_account_wallets", x => x.id);
                    table.ForeignKey(
                        name: "fk_orbit_account_wallets_orbit_accounts_account_id",
                        column: x => x.account_id,
                        principalTable: "orbit_accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "orbit_proposals",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    account_id = table.Column<int>(type: "integer", nullable: false),
                    model_version_id = table.Column<int>(type: "integer", nullable: false),
                    kind = table.Column<byte>(type: "smallint", nullable: false),
                    status = table.Column<byte>(type: "smallint", nullable: false),
                    revision = table.Column<int>(type: "integer", nullable: false),
                    mode = table.Column<byte>(type: "smallint", nullable: false),
                    nav_usd = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    targets_json = table.Column<string>(type: "text", nullable: false),
                    checks_json = table.Column<string>(type: "text", nullable: false),
                    required_approvals = table.Column<int>(type: "integer", nullable: false),
                    error = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by_user_id = table.Column<int>(type: "integer", nullable: false),
                    approved_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    started_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    completed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_orbit_proposals", x => x.id);
                    table.ForeignKey(
                        name: "fk_orbit_proposals_orbit_accounts_account_id",
                        column: x => x.account_id,
                        principalTable: "orbit_accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "orbit_subscriptions",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    account_id = table.Column<int>(type: "integer", nullable: false),
                    model_id = table.Column<int>(type: "integer", nullable: false),
                    model_version_id = table.Column<int>(type: "integer", nullable: false),
                    started_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ended_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    created_by_user_id = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_orbit_subscriptions", x => x.id);
                    table.ForeignKey(
                        name: "fk_orbit_subscriptions_orbit_accounts_account_id",
                        column: x => x.account_id,
                        principalTable: "orbit_accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "orbit_proposal_orders",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    proposal_id = table.Column<int>(type: "integer", nullable: false),
                    sequence = table.Column<int>(type: "integer", nullable: false),
                    instrument = table.Column<byte>(type: "smallint", nullable: false),
                    market_code = table.Column<int>(type: "integer", nullable: true),
                    wallet_id = table.Column<int>(type: "integer", nullable: true),
                    symbol = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    base_asset = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    quote_asset = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    side = table.Column<byte>(type: "smallint", nullable: false),
                    quantity = table.Column<decimal>(type: "numeric(28,10)", precision: 28, scale: 10, nullable: false),
                    reference_price = table.Column<decimal>(type: "numeric(28,10)", precision: 28, scale: 10, nullable: false),
                    notional_usd = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    option_right = table.Column<byte>(type: "smallint", nullable: true),
                    strike = table.Column<decimal>(type: "numeric(28,10)", precision: 28, scale: 10, nullable: true),
                    expiry = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    leverage = table.Column<int>(type: "integer", nullable: true),
                    reduce_only = table.Column<bool>(type: "boolean", nullable: false),
                    style = table.Column<byte>(type: "smallint", nullable: false),
                    twap_minutes = table.Column<int>(type: "integer", nullable: false),
                    pricing = table.Column<byte>(type: "smallint", nullable: false),
                    limit_price = table.Column<decimal>(type: "numeric(28,10)", precision: 28, scale: 10, nullable: true),
                    slice_min_quantity = table.Column<decimal>(type: "numeric(28,10)", precision: 28, scale: 10, nullable: true),
                    slice_max_quantity = table.Column<decimal>(type: "numeric(28,10)", precision: 28, scale: 10, nullable: true),
                    wait_seconds_between_orders = table.Column<int>(type: "integer", nullable: true),
                    keep_alive_seconds = table.Column<int>(type: "integer", nullable: true),
                    pause_price = table.Column<decimal>(type: "numeric(28,10)", precision: 28, scale: 10, nullable: true),
                    max_pauses = table.Column<int>(type: "integer", nullable: true),
                    max_price_deviation = table.Column<decimal>(type: "numeric(18,8)", precision: 18, scale: 8, nullable: true),
                    status = table.Column<byte>(type: "smallint", nullable: false),
                    filled_quantity = table.Column<decimal>(type: "numeric(28,10)", precision: 28, scale: 10, nullable: false),
                    average_price = table.Column<decimal>(type: "numeric(28,10)", precision: 28, scale: 10, nullable: false),
                    fees_usd = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    error = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_orbit_proposal_orders", x => x.id);
                    table.ForeignKey(
                        name: "fk_orbit_proposal_orders_orbit_proposals_proposal_id",
                        column: x => x.proposal_id,
                        principalTable: "orbit_proposals",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "orbit_orders",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    proposal_order_id = table.Column<int>(type: "integer", nullable: false),
                    client_order_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    venue_order_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    quantity = table.Column<decimal>(type: "numeric(28,10)", precision: 28, scale: 10, nullable: false),
                    limit_price = table.Column<decimal>(type: "numeric(28,10)", precision: 28, scale: 10, nullable: true),
                    status = table.Column<byte>(type: "smallint", nullable: false),
                    filled_quantity = table.Column<decimal>(type: "numeric(28,10)", precision: 28, scale: 10, nullable: false),
                    average_price = table.Column<decimal>(type: "numeric(28,10)", precision: 28, scale: 10, nullable: false),
                    fee = table.Column<decimal>(type: "numeric(28,10)", precision: 28, scale: 10, nullable: false),
                    fee_asset = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    placed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    error = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_orbit_orders", x => x.id);
                    table.ForeignKey(
                        name: "fk_orbit_orders_proposal_orders_proposal_order_id",
                        column: x => x.proposal_order_id,
                        principalTable: "orbit_proposal_orders",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "orbit_fills",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    order_id = table.Column<int>(type: "integer", nullable: false),
                    quantity = table.Column<decimal>(type: "numeric(28,10)", precision: 28, scale: 10, nullable: false),
                    price = table.Column<decimal>(type: "numeric(28,10)", precision: 28, scale: 10, nullable: false),
                    fee = table.Column<decimal>(type: "numeric(28,10)", precision: 28, scale: 10, nullable: false),
                    fee_asset = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    venue_trade_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    trade_time = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_orbit_fills", x => x.id);
                    table.ForeignKey(
                        name: "fk_orbit_fills_orders_order_id",
                        column: x => x.order_id,
                        principalTable: "orbit_orders",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_orbit_account_wallets_account_id_role_is_active",
                table: "orbit_account_wallets",
                columns: new[] { "account_id", "role", "is_active" });

            migrationBuilder.CreateIndex(
                name: "ix_orbit_account_wallets_wallet_id",
                table: "orbit_account_wallets",
                column: "wallet_id");

            migrationBuilder.CreateIndex(
                name: "ix_orbit_accounts_firm_id",
                table: "orbit_accounts",
                column: "firm_id");

            migrationBuilder.CreateIndex(
                name: "ix_orbit_approvals_subject_subject_id",
                table: "orbit_approvals",
                columns: new[] { "subject", "subject_id" });

            migrationBuilder.CreateIndex(
                name: "ix_orbit_audit_events_subject_type_subject_id",
                table: "orbit_audit_events",
                columns: new[] { "subject_type", "subject_id" });

            migrationBuilder.CreateIndex(
                name: "ix_orbit_backtest_runs_model_version_id_status",
                table: "orbit_backtest_runs",
                columns: new[] { "model_version_id", "status" });

            migrationBuilder.CreateIndex(
                name: "ix_orbit_fills_order_id",
                table: "orbit_fills",
                column: "order_id");

            migrationBuilder.CreateIndex(
                name: "ix_orbit_firms_name",
                table: "orbit_firms",
                column: "name");

            migrationBuilder.CreateIndex(
                name: "ix_orbit_halts_scope_account_id_released_at",
                table: "orbit_halts",
                columns: new[] { "scope", "account_id", "released_at" });

            migrationBuilder.CreateIndex(
                name: "ix_orbit_model_versions_model_id_version",
                table: "orbit_model_versions",
                columns: new[] { "model_id", "version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_orbit_models_code",
                table: "orbit_models",
                column: "code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_orbit_orders_client_order_id",
                table: "orbit_orders",
                column: "client_order_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_orbit_orders_proposal_order_id",
                table: "orbit_orders",
                column: "proposal_order_id");

            migrationBuilder.CreateIndex(
                name: "ix_orbit_orders_status",
                table: "orbit_orders",
                column: "status");

            migrationBuilder.CreateIndex(
                name: "ix_orbit_paper_holdings_account_id_instrument_symbol",
                table: "orbit_paper_holdings",
                columns: new[] { "account_id", "instrument", "symbol" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_orbit_position_snapshots_account_id_as_of",
                table: "orbit_position_snapshots",
                columns: new[] { "account_id", "as_of" });

            migrationBuilder.CreateIndex(
                name: "ix_orbit_proposal_orders_proposal_id",
                table: "orbit_proposal_orders",
                column: "proposal_id");

            migrationBuilder.CreateIndex(
                name: "ix_orbit_proposals_account_id",
                table: "orbit_proposals",
                column: "account_id");

            migrationBuilder.CreateIndex(
                name: "ix_orbit_proposals_status_mode",
                table: "orbit_proposals",
                columns: new[] { "status", "mode" });

            migrationBuilder.CreateIndex(
                name: "ix_orbit_subscriptions_account_id_ended_at",
                table: "orbit_subscriptions",
                columns: new[] { "account_id", "ended_at" });

            migrationBuilder.CreateIndex(
                name: "ix_orbit_subscriptions_model_id",
                table: "orbit_subscriptions",
                column: "model_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "orbit_account_wallets");

            migrationBuilder.DropTable(
                name: "orbit_approvals");

            migrationBuilder.DropTable(
                name: "orbit_audit_events");

            migrationBuilder.DropTable(
                name: "orbit_backtest_runs");

            migrationBuilder.DropTable(
                name: "orbit_fills");

            migrationBuilder.DropTable(
                name: "orbit_halts");

            migrationBuilder.DropTable(
                name: "orbit_model_versions");

            migrationBuilder.DropTable(
                name: "orbit_paper_holdings");

            migrationBuilder.DropTable(
                name: "orbit_position_snapshots");

            migrationBuilder.DropTable(
                name: "orbit_subscriptions");

            migrationBuilder.DropTable(
                name: "orbit_worker_heartbeats");

            migrationBuilder.DropTable(
                name: "orbit_orders");

            migrationBuilder.DropTable(
                name: "orbit_models");

            migrationBuilder.DropTable(
                name: "orbit_proposal_orders");

            migrationBuilder.DropTable(
                name: "orbit_proposals");

            migrationBuilder.DropTable(
                name: "orbit_accounts");

            migrationBuilder.DropTable(
                name: "orbit_firms");
        }
    }
}
