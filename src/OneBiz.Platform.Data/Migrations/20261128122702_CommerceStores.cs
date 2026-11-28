using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OneBiz.Platform.Data.Migrations
{
    /// <inheritdoc />
    public partial class CommerceStores : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "commerce_stores",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    url = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    publishable_key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    registered_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_commerce_stores", x => x.tenant_id);
                    table.ForeignKey(
                        name: "fk_commerce_stores_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            // Forced tenant isolation plus read-only grants for onebiz_app: the API only reads store registrations,
            // while provisioning writes them with owner rights.
            migrationBuilder.Sql("""
                ALTER TABLE commerce_stores ENABLE ROW LEVEL SECURITY;
                ALTER TABLE commerce_stores FORCE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON commerce_stores
                    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
                    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

                REVOKE INSERT, UPDATE, DELETE ON commerce_stores FROM onebiz_app;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP POLICY IF EXISTS tenant_isolation ON commerce_stores;
                ALTER TABLE commerce_stores NO FORCE ROW LEVEL SECURITY;
                ALTER TABLE commerce_stores DISABLE ROW LEVEL SECURITY;
                """);

            migrationBuilder.DropTable(
                name: "commerce_stores");
        }
    }
}
