using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OneBiz.Platform.Data.Migrations
{
    /// <inheritdoc />
    public partial class PlanPrices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.UpdateData(
                table: "plans",
                keyColumn: "code",
                keyValue: "business",
                columns: new[] { "monthly_price", "transaction_fee_percent" },
                values: new object[] { 149m, 0.3m });

            migrationBuilder.UpdateData(
                table: "plans",
                keyColumn: "code",
                keyValue: "free",
                column: "transaction_fee_percent",
                value: 2.0m);

            migrationBuilder.UpdateData(
                table: "plans",
                keyColumn: "code",
                keyValue: "growth",
                columns: new[] { "monthly_price", "transaction_fee_percent" },
                values: new object[] { 19m, 1.0m });

            migrationBuilder.UpdateData(
                table: "plans",
                keyColumn: "code",
                keyValue: "pro",
                column: "monthly_price",
                value: 69m);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.UpdateData(
                table: "plans",
                keyColumn: "code",
                keyValue: "business",
                columns: new[] { "monthly_price", "transaction_fee_percent" },
                values: new object[] { 199m, 0.25m });

            migrationBuilder.UpdateData(
                table: "plans",
                keyColumn: "code",
                keyValue: "free",
                column: "transaction_fee_percent",
                value: 1.0m);

            migrationBuilder.UpdateData(
                table: "plans",
                keyColumn: "code",
                keyValue: "growth",
                columns: new[] { "monthly_price", "transaction_fee_percent" },
                values: new object[] { 29m, 0.5m });

            migrationBuilder.UpdateData(
                table: "plans",
                keyColumn: "code",
                keyValue: "pro",
                column: "monthly_price",
                value: 99m);
        }
    }
}
