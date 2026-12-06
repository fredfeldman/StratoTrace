using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace StratoTrace.Data.Migrations
{
    /// <inheritdoc />
    public partial class InitialCatalog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "FrequencyPlan",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Region = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    FrequencyKhz = table.Column<int>(type: "INTEGER", nullable: false),
                    ExpectedType = table.Column<int>(type: "INTEGER", nullable: true),
                    IsEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    Notes = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FrequencyPlan", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "LaunchSites",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    StationId = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    Latitude = table.Column<double>(type: "REAL", nullable: false),
                    Longitude = table.Column<double>(type: "REAL", nullable: false),
                    AltitudeMeters = table.Column<double>(type: "REAL", nullable: false),
                    Country = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    UsualType = table.Column<int>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LaunchSites", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Sondes",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SerialNumber = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Type = table.Column<int>(type: "INTEGER", nullable: false),
                    FrequencyKhz = table.Column<int>(type: "INTEGER", nullable: false),
                    FirstHeard = table.Column<long>(type: "INTEGER", nullable: false),
                    LastHeard = table.Column<long>(type: "INTEGER", nullable: false),
                    FrameCount = table.Column<int>(type: "INTEGER", nullable: false),
                    LastLatitude = table.Column<double>(type: "REAL", nullable: true),
                    LastLongitude = table.Column<double>(type: "REAL", nullable: true),
                    LastAltitudeMeters = table.Column<double>(type: "REAL", nullable: true),
                    MaxAltitudeMeters = table.Column<double>(type: "REAL", nullable: true),
                    BurstAltitudeMeters = table.Column<double>(type: "REAL", nullable: true),
                    Subtype = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    LaunchSiteId = table.Column<int>(type: "INTEGER", nullable: true),
                    Notes = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Sondes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Sondes_LaunchSites_LaunchSiteId",
                        column: x => x.LaunchSiteId,
                        principalTable: "LaunchSites",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FrequencyPlan_Region_FrequencyKhz",
                table: "FrequencyPlan",
                columns: new[] { "Region", "FrequencyKhz" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LaunchSites_Name",
                table: "LaunchSites",
                column: "Name");

            migrationBuilder.CreateIndex(
                name: "IX_LaunchSites_StationId",
                table: "LaunchSites",
                column: "StationId");

            migrationBuilder.CreateIndex(
                name: "IX_Sondes_FrequencyKhz",
                table: "Sondes",
                column: "FrequencyKhz");

            migrationBuilder.CreateIndex(
                name: "IX_Sondes_LastHeard",
                table: "Sondes",
                column: "LastHeard");

            migrationBuilder.CreateIndex(
                name: "IX_Sondes_LaunchSiteId",
                table: "Sondes",
                column: "LaunchSiteId");

            migrationBuilder.CreateIndex(
                name: "IX_Sondes_SerialNumber",
                table: "Sondes",
                column: "SerialNumber",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FrequencyPlan");

            migrationBuilder.DropTable(
                name: "Sondes");

            migrationBuilder.DropTable(
                name: "LaunchSites");
        }
    }
}
