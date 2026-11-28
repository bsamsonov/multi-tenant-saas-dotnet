using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OneBiz.Platform.Data.Migrations
{
    /// <inheritdoc />
    public partial class CommissionLedger : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "commission_entries",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    source_event_id = table.Column<Guid>(type: "uuid", nullable: false),
                    payment_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    order_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    currency_code = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    captured_amount = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: false),
                    plan_code = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    rate_percent = table.Column<decimal>(type: "numeric(5,2)", precision: 5, scale: 2, nullable: false),
                    commission_amount = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: false),
                    period = table.Column<DateOnly>(type: "date", nullable: false),
                    captured_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    recorded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_commission_entries", x => x.id);
                    table.ForeignKey(
                        name: "fk_commission_entries_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_commission_entries_tenant_id_period",
                table: "commission_entries",
                columns: new[] { "tenant_id", "period" });

            migrationBuilder.CreateIndex(
                name: "ix_commission_entries_tenant_id_source_event_id",
                table: "commission_entries",
                columns: new[] { "tenant_id", "source_event_id" },
                unique: true);

            // Forced tenant isolation plus append-only grants for onebiz_app: the application role can
            // insert and read ledger rows, while corrections must be appended as new entries.
            migrationBuilder.Sql("""
                ALTER TABLE commission_entries ENABLE ROW LEVEL SECURITY;
                ALTER TABLE commission_entries FORCE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON commission_entries
                    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
                    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

                REVOKE UPDATE, DELETE ON commission_entries FROM onebiz_app;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                GRANT UPDATE, DELETE ON commission_entries TO onebiz_app;
                DROP POLICY IF EXISTS tenant_isolation ON commission_entries;
                ALTER TABLE commission_entries NO FORCE ROW LEVEL SECURITY;
                ALTER TABLE commission_entries DISABLE ROW LEVEL SECURITY;
                """);

            migrationBuilder.DropTable(
                name: "commission_entries");
        }
    }
}
