using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OneBiz.Platform.Data.Migrations
{
    /// <inheritdoc />
    public partial class CommerceReadModels : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "commerce_customers",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    customer_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    email = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    has_account = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_commerce_customers", x => new { x.tenant_id, x.customer_id });
                    table.ForeignKey(
                        name: "fk_commerce_customers_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "commerce_orders",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    order_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    display_id = table.Column<int>(type: "integer", nullable: false),
                    email = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    currency_code = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    total = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: false),
                    customer_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    payment_status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    captured_amount = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    placed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    captured_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_commerce_orders", x => new { x.tenant_id, x.order_id });
                    table.ForeignKey(
                        name: "fk_commerce_orders_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "inbox_events",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    event_id = table.Column<Guid>(type: "uuid", nullable: false),
                    type = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_inbox_events", x => new { x.tenant_id, x.event_id });
                    table.ForeignKey(
                        name: "fk_inbox_events_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_commerce_orders_tenant_id_placed_at",
                table: "commerce_orders",
                columns: new[] { "tenant_id", "placed_at" },
                descending: new[] { false, true });

            // Forced tenant isolation on all three tables. onebiz_app retains the default DML grants
            // because the Platform event consumer writes inbox rows and commerce projections under it.
            migrationBuilder.Sql("""
                ALTER TABLE inbox_events ENABLE ROW LEVEL SECURITY;
                ALTER TABLE inbox_events FORCE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON inbox_events
                    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
                    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

                ALTER TABLE commerce_orders ENABLE ROW LEVEL SECURITY;
                ALTER TABLE commerce_orders FORCE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON commerce_orders
                    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
                    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

                ALTER TABLE commerce_customers ENABLE ROW LEVEL SECURITY;
                ALTER TABLE commerce_customers FORCE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON commerce_customers
                    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
                    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP POLICY IF EXISTS tenant_isolation ON commerce_customers;
                ALTER TABLE commerce_customers NO FORCE ROW LEVEL SECURITY;
                ALTER TABLE commerce_customers DISABLE ROW LEVEL SECURITY;

                DROP POLICY IF EXISTS tenant_isolation ON commerce_orders;
                ALTER TABLE commerce_orders NO FORCE ROW LEVEL SECURITY;
                ALTER TABLE commerce_orders DISABLE ROW LEVEL SECURITY;

                DROP POLICY IF EXISTS tenant_isolation ON inbox_events;
                ALTER TABLE inbox_events NO FORCE ROW LEVEL SECURITY;
                ALTER TABLE inbox_events DISABLE ROW LEVEL SECURITY;
                """);

            migrationBuilder.DropTable(
                name: "commerce_customers");

            migrationBuilder.DropTable(
                name: "commerce_orders");

            migrationBuilder.DropTable(
                name: "inbox_events");
        }
    }
}
