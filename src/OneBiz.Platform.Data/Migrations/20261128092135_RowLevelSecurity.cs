using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OneBiz.Platform.Data.Migrations
{
    /// <summary>
    /// Least-privilege application role and row-level security on tenant-owned tables.
    /// The role is created without LOGIN; the migration service enables login with a password from configuration,
    /// so no secret ends up in a migration.
    /// </summary>
    public partial class RowLevelSecurity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'onebiz_app') THEN
                        CREATE ROLE onebiz_app NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
                    END IF;
                END $$;

                GRANT USAGE ON SCHEMA public TO onebiz_app;
                GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO onebiz_app;
                ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO onebiz_app;

                -- Reference data and migration bookkeeping are read-only or invisible for the application.
                REVOKE INSERT, UPDATE, DELETE ON plans FROM onebiz_app;
                REVOKE ALL ON __ef_migrations_history FROM onebiz_app;
                """);

            // FORCE: the policy applies to the table owner too (superusers always bypass RLS).
            // NULLIF: after a connection reset the setting is '' rather than missing; '' must mean "no tenant".
            migrationBuilder.Sql("""
                ALTER TABLE subscriptions ENABLE ROW LEVEL SECURITY;
                ALTER TABLE subscriptions FORCE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON subscriptions
                    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
                    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP POLICY IF EXISTS tenant_isolation ON subscriptions;
                ALTER TABLE subscriptions NO FORCE ROW LEVEL SECURITY;
                ALTER TABLE subscriptions DISABLE ROW LEVEL SECURITY;
                REVOKE ALL ON ALL TABLES IN SCHEMA public FROM onebiz_app;
                ALTER DEFAULT PRIVILEGES IN SCHEMA public REVOKE SELECT, INSERT, UPDATE, DELETE ON TABLES FROM onebiz_app;
                REVOKE USAGE ON SCHEMA public FROM onebiz_app;
                """);
        }
    }
}
