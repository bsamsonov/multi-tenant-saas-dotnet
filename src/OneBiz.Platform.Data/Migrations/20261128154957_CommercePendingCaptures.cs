using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OneBiz.Platform.Data.Migrations
{
    /// <inheritdoc />
    public partial class CommercePendingCaptures : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "commerce_pending_captures",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    payment_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    order_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    amount = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: false),
                    currency_code = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    captured_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_commerce_pending_captures", x => new { x.tenant_id, x.payment_id });
                    table.ForeignKey(
                        name: "fk_commerce_pending_captures_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_commerce_pending_captures_tenant_id_order_id",
                table: "commerce_pending_captures",
                columns: new[] { "tenant_id", "order_id" });

            migrationBuilder.Sql("""
                ALTER TABLE commerce_pending_captures ENABLE ROW LEVEL SECURITY;
                ALTER TABLE commerce_pending_captures FORCE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON commerce_pending_captures
                    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
                    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP POLICY IF EXISTS tenant_isolation ON commerce_pending_captures;
                ALTER TABLE commerce_pending_captures NO FORCE ROW LEVEL SECURITY;
                ALTER TABLE commerce_pending_captures DISABLE ROW LEVEL SECURITY;
                """);

            migrationBuilder.DropTable(
                name: "commerce_pending_captures");
        }
    }
}
