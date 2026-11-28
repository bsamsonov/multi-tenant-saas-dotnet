using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OneBiz.Platform.Data.Migrations
{
    /// <summary>
    /// The tenant catalog is read-only for the application role. Tenants are provisioned with owner rights
    /// (migration service), never by a tenant-scoped request. Without this, a request scoped to tenant A could delete
    /// tenant B: <c>tenants</c> has no RLS, and the <c>ON DELETE CASCADE</c> into <c>subscriptions</c> is a
    /// referential action, which PostgreSQL runs without row-level security.
    /// </summary>
    public partial class LockTenantCatalog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("REVOKE INSERT, UPDATE, DELETE ON tenants FROM onebiz_app;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("GRANT INSERT, UPDATE, DELETE ON tenants TO onebiz_app;");
        }
    }
}
