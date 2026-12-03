using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyMascada.WebAPI.Migrations
{
    /// <inheritdoc />
    public partial class AddBankConnectionProviderBalance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "ProviderAvailableBalance",
                table: "BankConnections",
                type: "numeric",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ProviderBalance",
                table: "BankConnections",
                type: "numeric",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ProviderBalanceAsOf",
                table: "BankConnections",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProviderBalanceCurrency",
                table: "BankConnections",
                type: "character varying(3)",
                maxLength: 3,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ProviderBalanceFetchedAt",
                table: "BankConnections",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ProviderAvailableBalance",
                table: "BankConnections");

            migrationBuilder.DropColumn(
                name: "ProviderBalance",
                table: "BankConnections");

            migrationBuilder.DropColumn(
                name: "ProviderBalanceAsOf",
                table: "BankConnections");

            migrationBuilder.DropColumn(
                name: "ProviderBalanceCurrency",
                table: "BankConnections");

            migrationBuilder.DropColumn(
                name: "ProviderBalanceFetchedAt",
                table: "BankConnections");
        }
    }
}
