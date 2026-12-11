using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mcop.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class CoreAuthenticationIdentityBinding : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                UPDATE platform.platform_users
                SET "DirectoryExternalId" = lower("DirectoryExternalId")
                WHERE "DirectoryExternalId" ~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$';

                -- Releases before immutable OIDC binding resolved users by e-mail. A legitimate
                -- UPN change could therefore leave two historical platform-user rows for the same
                -- Entra object. Preserve those rows (and their historical actor references), but
                -- retain only the identity with the strongest recent access evidence as canonical.
                CREATE TEMP TABLE mcop_identity_collision_losers ON COMMIT DROP AS
                WITH ranked_identities AS
                (
                    SELECT
                        user_record."Id" AS actor_id,
                        user_record."TenantId" AS tenant_id,
                        user_record."DirectoryExternalId" AS directory_external_id,
                        row_number() OVER
                        (
                            PARTITION BY user_record."TenantId", user_record."DirectoryExternalId"
                            ORDER BY
                                (
                                    SELECT max(active_session."LastSeenAt")
                                    FROM platform.sessions AS active_session
                                    WHERE active_session."ActorId" = user_record."Id"
                                      AND active_session."RevokedAt" IS NULL
                                      AND active_session."IdleExpiresAt" > CURRENT_TIMESTAMP
                                      AND active_session."AbsoluteExpiresAt" > CURRENT_TIMESTAMP
                                      AND EXISTS
                                      (
                                          SELECT 1
                                          FROM platform.tenant_access_grants AS session_grant
                                          WHERE session_grant."ActorId" = user_record."Id"
                                            AND session_grant."TenantId" = user_record."TenantId"
                                            AND session_grant."Status" = 'active'
                                            AND session_grant."CustomerApprovedAt" IS NOT NULL
                                            AND (session_grant."ExpiresAt" IS NULL OR session_grant."ExpiresAt" > CURRENT_TIMESTAMP)
                                      )
                                ) DESC NULLS LAST,
                                (
                                    SELECT max(active_grant."UpdatedAt")
                                    FROM platform.tenant_access_grants AS active_grant
                                    WHERE active_grant."ActorId" = user_record."Id"
                                      AND active_grant."TenantId" = user_record."TenantId"
                                      AND active_grant."Status" = 'active'
                                      AND active_grant."CustomerApprovedAt" IS NOT NULL
                                      AND (active_grant."ExpiresAt" IS NULL OR active_grant."ExpiresAt" > CURRENT_TIMESTAMP)
                                ) DESC NULLS LAST,
                                (
                                    SELECT max(any_session."LastSeenAt")
                                    FROM platform.sessions AS any_session
                                    WHERE any_session."ActorId" = user_record."Id"
                                ) DESC NULLS LAST,
                                user_record."Id"
                        ) AS identity_rank
                    FROM platform.platform_users AS user_record
                )
                SELECT actor_id, tenant_id, directory_external_id
                FROM ranked_identities
                WHERE identity_rank > 1;

                -- A quarantined historical row must not keep an authenticated session or an
                -- active tenant grant. Other FK-backed history stays attached to the original actor.
                UPDATE platform.sessions AS session_record
                SET "RevokedAt" = CURRENT_TIMESTAMP
                FROM mcop_identity_collision_losers AS loser
                WHERE session_record."ActorId" = loser.actor_id
                  AND session_record."RevokedAt" IS NULL;

                UPDATE platform.tenant_access_grants AS grant_record
                SET "Status" = 'revoked',
                    "UpdatedAt" = CURRENT_TIMESTAMP
                FROM mcop_identity_collision_losers AS loser
                WHERE grant_record."ActorId" = loser.actor_id
                  AND grant_record."TenantId" = loser.tenant_id
                  AND grant_record."Status" = 'active';

                UPDATE platform.platform_users AS user_record
                SET "DirectoryExternalId" =
                    'urn:mcop:quarantined-identity-collision:' || user_record."Id"::text
                FROM mcop_identity_collision_losers AS loser
                WHERE user_record."Id" = loser.actor_id;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_platform_users_TenantId_DirectoryExternalId",
                schema: "platform",
                table: "platform_users",
                columns: new[] { "TenantId", "DirectoryExternalId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_platform_users_TenantId_DirectoryExternalId",
                schema: "platform",
                table: "platform_users");
        }
    }
}
