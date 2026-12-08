using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GentleBook.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddCustomerCareRecall : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "RecallDefaultWeeks",
                table: "TenantSettings",
                type: "int",
                nullable: false,
                defaultValue: 6);

            migrationBuilder.AddColumn<string>(
                name: "RecallEmailText",
                table: "TenantSettings",
                type: "nvarchar(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RecallIntervalWeeks",
                table: "Services",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastRecallSentAt",
                table: "Customers",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "MarketingConsentAt",
                table: "Customers",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "MarketingConsentRequestedAt",
                table: "Customers",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MarketingConsentSource",
                table: "Customers",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "MarketingOptOutAt",
                table: "Customers",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MarketingToken",
                table: "Customers",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Customers_MarketingToken",
                table: "Customers",
                column: "MarketingToken",
                unique: true,
                filter: "[MarketingToken] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Customers_MarketingToken",
                table: "Customers");

            migrationBuilder.DropColumn(
                name: "RecallDefaultWeeks",
                table: "TenantSettings");

            migrationBuilder.DropColumn(
                name: "RecallEmailText",
                table: "TenantSettings");

            migrationBuilder.DropColumn(
                name: "RecallIntervalWeeks",
                table: "Services");

            migrationBuilder.DropColumn(
                name: "LastRecallSentAt",
                table: "Customers");

            migrationBuilder.DropColumn(
                name: "MarketingConsentAt",
                table: "Customers");

            migrationBuilder.DropColumn(
                name: "MarketingConsentRequestedAt",
                table: "Customers");

            migrationBuilder.DropColumn(
                name: "MarketingConsentSource",
                table: "Customers");

            migrationBuilder.DropColumn(
                name: "MarketingOptOutAt",
                table: "Customers");

            migrationBuilder.DropColumn(
                name: "MarketingToken",
                table: "Customers");
        }
    }
}
