using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OneBiz.Platform.Data.Migrations
{
    /// <summary>
    /// The one privileged path for self-service signup. The application role keeps no INSERT on <c>tenants</c>
    /// (<see cref="LockTenantCatalog"/>); instead it may execute <c>provision_tenant</c>, which runs with the rights of
    /// the migration (owner) role and can do exactly one thing: insert a new tenant and its first active subscription.
    /// A tenant-scoped request still cannot update or delete any tenant.
    /// </summary>
    /// <remarks>
    /// <para><c>SECURITY DEFINER</c> with a fixed <c>search_path</c>, so a caller cannot shadow <c>tenants</c>,
    /// <c>plans</c> or built-in functions with objects of its own.</para>
    /// <para><c>subscriptions</c> has FORCED row-level security, which binds the owner too. The function sets
    /// <c>app.tenant_id</c> to the new tenant before the insert, so the regular <c>WITH CHECK</c> policy passes
    /// (no policy exception, no BYPASSRLS). The <c>SET app.tenant_id = ''</c> clause on the function makes
    /// PostgreSQL save the caller's value on entry and restore it on exit, so the transaction-local setting does not
    /// outlive the call: neither the rest of the caller's transaction nor the pooled session sees the new tenant.</para>
    /// <para>Arguments are validated here as well as in the API (defence in depth): slug format, name, plan.</para>
    /// </remarks>
    public partial class ProvisionTenantFunction : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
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

                    -- A taken slug fails here with unique_violation on ix_tenants_slug.
                    INSERT INTO tenants (id, slug, name, release_channel, created_at)
                    VALUES (p_id, p_slug, p_name, 'Stable', p_created_at);

                    -- is_local = true, and the function's SET clause restores the previous value on exit.
                    PERFORM set_config('app.tenant_id', p_id::text, true);
                    INSERT INTO subscriptions (id, tenant_id, plan_code, status, started_at, ended_at)
                    VALUES (uuidv7(), p_id, p_plan_code, 'Active', p_created_at, NULL);

                    RETURN p_id;
                END
                $$;

                REVOKE ALL ON FUNCTION provision_tenant(uuid, text, text, text, timestamptz) FROM PUBLIC;
                GRANT EXECUTE ON FUNCTION provision_tenant(uuid, text, text, text, timestamptz) TO onebiz_app;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS provision_tenant(uuid, text, text, text, timestamptz);");
        }
    }
}
