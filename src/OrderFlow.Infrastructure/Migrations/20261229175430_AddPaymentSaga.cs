using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OrderFlow.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPaymentSaga : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateSequence<long>(
                name: "PaymentAdmissionBudget",
                maxValue: 20000L);

            migrationBuilder.CreateTable(
                name: "PaymentAdmissions",
                columns: table => new { RequestId = table.Column<Guid>(type: "uuid", nullable: false) },
                constraints: table => table.PrimaryKey("PK_PaymentAdmissions", x => x.RequestId));

            migrationBuilder.CreateTable(
                name: "PaymentSagas",
                columns: table => new
                {
                    OrderId = table.Column<Guid>(type: "uuid", nullable: false),
                    PaymentId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestMessageId = table.Column<Guid>(type: "uuid", nullable: false),
                    CancelMessageId = table.Column<Guid>(type: "uuid", nullable: false),
                    State = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    PaymentVersion = table.Column<int>(type: "integer", nullable: false),
                    DeadlineAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    InventoryReserved = table.Column<bool>(type: "boolean", nullable: false),
                    CancellationReason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentSagas", x => x.OrderId);
                    table.ForeignKey(
                        name: "FK_PaymentSagas_Orders_OrderId",
                        column: x => x.OrderId,
                        principalTable: "Orders",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PaymentSagas_PaymentId",
                table: "PaymentSagas",
                column: "PaymentId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentSagas_State_DeadlineAtUtc",
                table: "PaymentSagas",
                columns: new[] { "State", "DeadlineAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PaymentSagas");
            migrationBuilder.DropTable(name: "PaymentAdmissions");
            migrationBuilder.DropSequence(name: "PaymentAdmissionBudget");
        }
    }
}
