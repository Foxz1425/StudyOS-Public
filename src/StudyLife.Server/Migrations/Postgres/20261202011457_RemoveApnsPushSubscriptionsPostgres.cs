using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace StudyLife.Server.Migrations.Postgres
{
    /// <inheritdoc />
    public partial class RemoveApnsPushSubscriptionsPostgres : Migration
    {
        /// <inheritdoc />
        // Twin of the SQLite migration RemoveApnsPushSubscriptions: data only, deletes the rows of
        // the retired direct Apple way. LiveActivityTokens stay (the relay way uses them).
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
