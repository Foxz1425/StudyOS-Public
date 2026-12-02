using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace StudyLife.Server.Migrations
{
    /// <inheritdoc />
    public partial class RemoveApnsPushSubscriptions : Migration
    {
        /// <inheritdoc />
        // Data only, no schema change: the direct Apple way is gone, so a push subscription with
        // Channel = 'apns' (a device token stored for it) can never be served again. The device's
        // own registration is its relay registration. LiveActivityTokens are not touched: the
        // relay way pushes through them (it joins a token to its device's relay registration by
        // the sign-in session; a token without a session is removed by the worker at its next push).
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""DELETE FROM "PushSubscriptions" WHERE "Channel" = 'apns';""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The deleted rows held device tokens that are not recoverable; the app registers its
            // relay registration again on its own.
        }
    }
}
