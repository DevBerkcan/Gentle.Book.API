using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GentleBook.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddHairLengthPricing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DurationLong",
                table: "Services",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "DurationMedium",
                table: "Services",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "HairLengthPricing",
                table: "Services",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<decimal>(
                name: "PriceLong",
                table: "Services",
                type: "decimal(10,2)",
                precision: 10,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "PriceMedium",
                table: "Services",
                type: "decimal(10,2)",
                precision: 10,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HairLength",
                table: "Bookings",
                type: "nvarchar(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "PriceOverride",
                table: "Bookings",
                type: "decimal(10,2)",
                precision: 10,
                scale: 2,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DurationLong",
                table: "Services");

            migrationBuilder.DropColumn(
                name: "DurationMedium",
                table: "Services");

            migrationBuilder.DropColumn(
                name: "HairLengthPricing",
                table: "Services");

            migrationBuilder.DropColumn(
                name: "PriceLong",
                table: "Services");

            migrationBuilder.DropColumn(
                name: "PriceMedium",
                table: "Services");

            migrationBuilder.DropColumn(
                name: "HairLength",
                table: "Bookings");

            migrationBuilder.DropColumn(
                name: "PriceOverride",
                table: "Bookings");
        }
    }
}
