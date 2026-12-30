using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FieldTrack.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// The index the hourly purge of old Reading keys reads (#232); ADR 0003 says why it is a B-tree and not BRIN.
    /// Hand-written like the table, which is not in the EF model.
    /// <para>
    /// The build blocks writes to <c>reading_keys</c>, and so ingest, until it is done, but not reads. Nothing is lost:
    /// a batch that times out is redelivered (ADR 0004). A host that migrates at startup has not started ingest yet.
    /// Migrating a large table as a release step needs a longer <c>Command Timeout</c> in the connection string than
    /// Npgsql's 30 s.
    /// </para>
    /// </summary>
    public partial class ReadingKeyDeviceTimeIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql("CREATE INDEX ix_reading_keys_device_time ON reading_keys (device_time)");

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql("DROP INDEX ix_reading_keys_device_time");
    }
}
