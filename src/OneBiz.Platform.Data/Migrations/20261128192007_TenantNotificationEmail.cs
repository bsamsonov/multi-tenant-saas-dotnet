using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OneBiz.Platform.Data.Migrations
{
    /// <summary>
    /// Adds <c>tenants.notification_email</c> and extends <c>provision_tenant</c> with an optional
    /// <c>p_notification_email</c> argument so self-service signup can record the verified owner address
    /// without granting <c>onebiz_app</c> direct write privileges on <c>tenants</c> (ADR-003).
    /// </summary>
    public partial class TenantNotificationEmail : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "notification_email",
                table: "tenants",
                type: "character varying(320)",
                maxLength: 320,
                nullable: true);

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
                    INSERT INTO tenants (id, slug, name, release_channel, notification_email, created_at)
                    VALUES (p_id, p_slug, p_name, 'Stable', p_notification_email, p_created_at);

                    -- is_local = true, and the function's SET clause restores the previous value on exit.
                    PERFORM set_config('app.tenant_id', p_id::text, true);
                    INSERT INTO subscriptions (id, tenant_id, plan_code, status, started_at, ended_at)
                    VALUES (uuidv7(), p_id, p_plan_code, 'Active', p_created_at, NULL);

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

            migrationBuilder.DropColumn(
                name: "notification_email",
                table: "tenants");
        }
    }
}
