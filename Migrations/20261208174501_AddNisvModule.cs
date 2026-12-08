using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GentleBook.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddNisvModule : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "NisvEnabled",
                table: "TenantSettings",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "NisvEnabledAt",
                table: "TenantSettings",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NisvTechnology",
                table: "Services",
                type: "nvarchar(30)",
                maxLength: 30,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "NisvConsultations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Technology = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: false),
                    CustomerName = table.Column<string>(type: "nvarchar(250)", maxLength: 250, nullable: false),
                    CustomerBirthDate = table.Column<DateOnly>(type: "date", nullable: true),
                    ServiceId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ServiceName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    EmployeeId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ConsultantName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    ConsultedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ExplainedProcedure = table.Column<bool>(type: "bit", nullable: false),
                    ExplainedRisks = table.Column<bool>(type: "bit", nullable: false),
                    ExplainedAlternatives = table.Column<bool>(type: "bit", nullable: false),
                    TreatmentPlan = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: false),
                    MedicalClarificationAdvised = table.Column<bool>(type: "bit", nullable: false),
                    MedicalClarificationNote = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    ContraindicationNotes = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: true),
                    Notes = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: true),
                    ConsentGiven = table.Column<bool>(type: "bit", nullable: false),
                    ConsentSignerName = table.Column<string>(type: "nvarchar(250)", maxLength: 250, nullable: false),
                    SignatureDataUrl = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    DeleteAfter = table.Column<DateOnly>(type: "date", nullable: false),
                    VoidedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    VoidReason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CreatedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NisvConsultations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_NisvConsultations_Customers_CustomerId",
                        column: x => x.CustomerId,
                        principalTable: "Customers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_NisvConsultations_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateTable(
                name: "NisvDevices",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Technology = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Manufacturer = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    Model = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    SerialNumber = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Location = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    InstalledOn = table.Column<DateOnly>(type: "date", nullable: true),
                    ReportedToAuthorityOn = table.Column<DateOnly>(type: "date", nullable: true),
                    AuthorityName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    DecommissionedOn = table.Column<DateOnly>(type: "date", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NisvDevices", x => x.Id);
                    table.ForeignKey(
                        name: "FK_NisvDevices_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "NisvQualifications",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    EmployeeId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Technology = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: false),
                    CertifiedOn = table.Column<DateOnly>(type: "date", nullable: false),
                    ValidUntil = table.Column<DateOnly>(type: "date", nullable: false),
                    CertificationBody = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    CertificateNumber = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Notes = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NisvQualifications", x => x.Id);
                    table.ForeignKey(
                        name: "FK_NisvQualifications_Employees_EmployeeId",
                        column: x => x.EmployeeId,
                        principalTable: "Employees",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_NisvQualifications_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateTable(
                name: "NisvTreatmentRecords",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Technology = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: false),
                    ConsultationId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CustomerName = table.Column<string>(type: "nvarchar(250)", maxLength: 250, nullable: false),
                    BookingId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ServiceId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ServiceName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    EmployeeId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    OperatorName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    DeviceId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    DeviceName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    TreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    BodyArea = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    SkinType = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Parameters = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    DeviceCheckDone = table.Column<bool>(type: "bit", nullable: false),
                    ContraindicationsChecked = table.Column<bool>(type: "bit", nullable: false),
                    TestPatch = table.Column<bool>(type: "bit", nullable: false),
                    SkinReaction = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    Notes = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: true),
                    DeleteAfter = table.Column<DateOnly>(type: "date", nullable: false),
                    VoidedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    VoidReason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CreatedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NisvTreatmentRecords", x => x.Id);
                    table.ForeignKey(
                        name: "FK_NisvTreatmentRecords_Customers_CustomerId",
                        column: x => x.CustomerId,
                        principalTable: "Customers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_NisvTreatmentRecords_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateTable(
                name: "NisvDeviceLogEntries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DeviceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Type = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: false),
                    OccurredOn = table.Column<DateOnly>(type: "date", nullable: false),
                    Description = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    PerformedBy = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    EmployeeId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    EmployeeName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CreatedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NisvDeviceLogEntries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_NisvDeviceLogEntries_NisvDevices_DeviceId",
                        column: x => x.DeviceId,
                        principalTable: "NisvDevices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_NisvDeviceLogEntries_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateIndex(
                name: "IX_NisvConsultations_CustomerId",
                table: "NisvConsultations",
                column: "CustomerId");

            migrationBuilder.CreateIndex(
                name: "IX_NisvConsultations_DeleteAfter",
                table: "NisvConsultations",
                column: "DeleteAfter");

            migrationBuilder.CreateIndex(
                name: "IX_NisvConsultations_TenantId_CustomerId",
                table: "NisvConsultations",
                columns: new[] { "TenantId", "CustomerId" });

            migrationBuilder.CreateIndex(
                name: "IX_NisvDeviceLogEntries_DeviceId",
                table: "NisvDeviceLogEntries",
                column: "DeviceId");

            migrationBuilder.CreateIndex(
                name: "IX_NisvDeviceLogEntries_TenantId_DeviceId",
                table: "NisvDeviceLogEntries",
                columns: new[] { "TenantId", "DeviceId" });

            migrationBuilder.CreateIndex(
                name: "IX_NisvDevices_TenantId",
                table: "NisvDevices",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_NisvQualifications_EmployeeId",
                table: "NisvQualifications",
                column: "EmployeeId");

            migrationBuilder.CreateIndex(
                name: "IX_NisvQualifications_TenantId_EmployeeId",
                table: "NisvQualifications",
                columns: new[] { "TenantId", "EmployeeId" });

            migrationBuilder.CreateIndex(
                name: "IX_NisvTreatmentRecords_CustomerId",
                table: "NisvTreatmentRecords",
                column: "CustomerId");

            migrationBuilder.CreateIndex(
                name: "IX_NisvTreatmentRecords_DeleteAfter",
                table: "NisvTreatmentRecords",
                column: "DeleteAfter");

            migrationBuilder.CreateIndex(
                name: "IX_NisvTreatmentRecords_TenantId_CustomerId",
                table: "NisvTreatmentRecords",
                columns: new[] { "TenantId", "CustomerId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "NisvConsultations");

            migrationBuilder.DropTable(
                name: "NisvDeviceLogEntries");

            migrationBuilder.DropTable(
                name: "NisvQualifications");

            migrationBuilder.DropTable(
                name: "NisvTreatmentRecords");

            migrationBuilder.DropTable(
                name: "NisvDevices");

            migrationBuilder.DropColumn(
                name: "NisvEnabled",
                table: "TenantSettings");

            migrationBuilder.DropColumn(
                name: "NisvEnabledAt",
                table: "TenantSettings");

            migrationBuilder.DropColumn(
                name: "NisvTechnology",
                table: "Services");
        }
    }
}
