using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OneBiz.Platform.Data.Migrations
{
    /// <inheritdoc />
    public partial class TenantNotificationSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "tenant_notification_settings",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    email = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_tenant_notification_settings", x => x.tenant_id);
                    table.ForeignKey(
                        name: "fk_tenant_notification_settings_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            // Forced tenant isolation: the address is PII, so unlike the tenants catalog it must not be readable
            // across tenants by the application role. Default DML grants stay, as on the commerce read models.
            migrationBuilder.Sql("""
                ALTER TABLE tenant_notification_settings ENABLE ROW LEVEL SECURITY;
                ALTER TABLE tenant_notification_settings FORCE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON tenant_notification_settings
                    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
                    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);
                """);

            // Extends provision_tenant with an optional owner address so self-service signup can record it without
            // granting onebiz_app direct write privileges on tenants (ADR-003). The settings row is written after
            // app.tenant_id is set, as for subscriptions.
            migrationBuilder.Sql("""
                DROP FUNCTION provision_tenant(uuid, text, text, text, timestamptz);

                CREATE FUNCTION provision_tenant(
                    p_id uuid, p_slug text, p_name text, p_plan_code text, p_created_at timestamptz,
                    p_notification_email text DEFAULT NULL)
                RETURNS uuid
                LANGUAGE plpgsql
                SECURITY DEFINER
                SET search_path = pg_catalog, public
                SET app.tenant_id = ''
                AS $$
                BEGIN
                    IF p_id IS NULL OR p_created_at IS NULL THEN
                        RAISE EXCEPTION 'provision_tenant: id and created_at are required'
                            USING ERRCODE = 'invalid_parameter_value';
                    END IF;
                    IF p_slug IS NULL OR p_slug !~ '^[a-z0-9](?:[a-z0-9-]{1,38}[a-z0-9])$' OR strpos(p_slug, '--') > 0 THEN
                        RAISE EXCEPTION 'provision_tenant: invalid slug %', quote_nullable(p_slug)
                            USING ERRCODE = 'invalid_parameter_value';
                    END IF;
                    IF p_name IS NULL OR p_name <> btrim(p_name) OR char_length(p_name) NOT BETWEEN 1 AND 100 THEN
                        RAISE EXCEPTION 'provision_tenant: name must be trimmed and 1 to 100 characters long'
                            USING ERRCODE = 'invalid_parameter_value';
                    END IF;
                    IF NOT EXISTS (SELECT 1 FROM plans WHERE code = p_plan_code) THEN
                        RAISE EXCEPTION 'provision_tenant: unknown plan %', quote_nullable(p_plan_code)
                            USING ERRCODE = 'invalid_parameter_value';
                    END IF;
                    IF p_notification_email IS NOT NULL AND (
                        p_notification_email <> btrim(p_notification_email)
                        OR char_length(p_notification_email) NOT BETWEEN 1 AND 320
                        OR p_notification_email ~ '[[:cntrl:]]'
                    ) THEN
                        RAISE EXCEPTION 'provision_tenant: notification_email must be trimmed and 1 to 320 characters without control characters'
                            USING ERRCODE = 'invalid_parameter_value';
                    END IF;

                    -- A taken slug fails here with unique_violation on ix_tenants_slug.
                    INSERT INTO tenants (id, slug, name, release_channel, created_at)
                    VALUES (p_id, p_slug, p_name, 'Stable', p_created_at);

                    -- is_local = true, and the function's SET clause restores the previous value on exit.
                    PERFORM set_config('app.tenant_id', p_id::text, true);
                    INSERT INTO subscriptions (id, tenant_id, plan_code, status, started_at, ended_at)
                    VALUES (uuidv7(), p_id, p_plan_code, 'Active', p_created_at, NULL);

                    IF p_notification_email IS NOT NULL THEN
                        INSERT INTO tenant_notification_settings (tenant_id, email, updated_at)
                        VALUES (p_id, p_notification_email, p_created_at);
                    END IF;

                    RETURN p_id;
                END
                $$;

                REVOKE ALL ON FUNCTION provision_tenant(uuid, text, text, text, timestamptz, text) FROM PUBLIC;
                GRANT EXECUTE ON FUNCTION provision_tenant(uuid, text, text, text, timestamptz, text) TO onebiz_app;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP FUNCTION IF EXISTS provision_tenant(uuid, text, text, text, timestamptz, text);

                CREATE FUNCTION provision_tenant(
                    p_id uuid, p_slug text, p_name text, p_plan_code text, p_created_at timestamptz)
                RETURNS uuid
                LANGUAGE plpgsql
                SECURITY DEFINER
                SET search_path = pg_catalog, public
                SET app.tenant_id = ''
                AS $$
                BEGIN
                    IF p_id IS NULL OR p_created_at IS NULL THEN
                        RAISE EXCEPTION 'provision_tenant: id and created_at are required'
                            USING ERRCODE = 'invalid_parameter_value';
                    END IF;
                    IF p_slug IS NULL OR p_slug !~ '^[a-z0-9](?:[a-z0-9-]{1,38}[a-z0-9])$' OR strpos(p_slug, '--') > 0 THEN
                        RAISE EXCEPTION 'provision_tenant: invalid slug %', quote_nullable(p_slug)
                            USING ERRCODE = 'invalid_parameter_value';
                    END IF;
                    IF p_name IS NULL OR p_name <> btrim(p_name) OR char_length(p_name) NOT BETWEEN 1 AND 100 THEN
                        RAISE EXCEPTION 'provision_tenant: name must be trimmed and 1 to 100 characters long'
                            USING ERRCODE = 'invalid_parameter_value';
                    END IF;
                    IF NOT EXISTS (SELECT 1 FROM plans WHERE code = p_plan_code) THEN
                        RAISE EXCEPTION 'provision_tenant: unknown plan %', quote_nullable(p_plan_code)
                            USING ERRCODE = 'invalid_parameter_value';
                    END IF;

                    INSERT INTO tenants (id, slug, name, release_channel, created_at)
                    VALUES (p_id, p_slug, p_name, 'Stable', p_created_at);

                    PERFORM set_config('app.tenant_id', p_id::text, true);
                    INSERT INTO subscriptions (id, tenant_id, plan_code, status, started_at, ended_at)
                    VALUES (uuidv7(), p_id, p_plan_code, 'Active', p_created_at, NULL);

                    RETURN p_id;
                END
                $$;

                REVOKE ALL ON FUNCTION provision_tenant(uuid, text, text, text, timestamptz) FROM PUBLIC;
                GRANT EXECUTE ON FUNCTION provision_tenant(uuid, text, text, text, timestamptz) TO onebiz_app;
                """);

            migrationBuilder.Sql("""
                DROP POLICY IF EXISTS tenant_isolation ON tenant_notification_settings;
                ALTER TABLE tenant_notification_settings NO FORCE ROW LEVEL SECURITY;
                ALTER TABLE tenant_notification_settings DISABLE ROW LEVEL SECURITY;
                """);

            migrationBuilder.DropTable(
                name: "tenant_notification_settings");
        }
    }
}
