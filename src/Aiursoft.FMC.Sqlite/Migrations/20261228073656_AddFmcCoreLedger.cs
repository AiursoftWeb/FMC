using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiursoft.FMC.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddFmcCoreLedger : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AccountingPeriodLocks",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Period = table.Column<string>(type: "TEXT", maxLength: 7, nullable: false),
                    IsClosed = table.Column<bool>(type: "INTEGER", nullable: false),
                    ClosedByUserId = table.Column<string>(type: "TEXT", maxLength: 255, nullable: true),
                    ClosedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AccountingPeriodLocks", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AccountingPeriodLocks_AspNetUsers_ClosedByUserId",
                        column: x => x.ClosedByUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Accounts",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Code = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Category = table.Column<int>(type: "INTEGER", nullable: false),
                    NormalBalance = table.Column<int>(type: "INTEGER", nullable: false),
                    ParentId = table.Column<int>(type: "INTEGER", nullable: true),
                    IsEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    IsSystemPreset = table.Column<bool>(type: "INTEGER", nullable: false),
                    AllowNegativeBalance = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Accounts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Accounts_Accounts_ParentId",
                        column: x => x.ParentId,
                        principalTable: "Accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ProjectTags",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Code = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    ColorHex = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Stage = table.Column<int>(type: "INTEGER", nullable: false),
                    CustomerName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    ExternalContractNo = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    ManagerUserId = table.Column<string>(type: "TEXT", maxLength: 255, nullable: true),
                    ContractAmount = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: true),
                    SpendingCap = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: true),
                    IsArchived = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProjectTags", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ProjectTags_AspNetUsers_ManagerUserId",
                        column: x => x.ManagerUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Vouchers",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AccountingPeriod = table.Column<string>(type: "TEXT", maxLength: 7, nullable: false),
                    VoucherDate = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    WordNo = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Summary = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    Status = table.Column<int>(type: "INTEGER", nullable: false),
                    SourceType = table.Column<int>(type: "INTEGER", nullable: false),
                    ReversedVoucherId = table.Column<int>(type: "INTEGER", nullable: true),
                    CreatedByUserId = table.Column<string>(type: "TEXT", maxLength: 255, nullable: false),
                    PostedByUserId = table.Column<string>(type: "TEXT", maxLength: 255, nullable: true),
                    PostedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Vouchers", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Vouchers_AspNetUsers_CreatedByUserId",
                        column: x => x.CreatedByUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Vouchers_AspNetUsers_PostedByUserId",
                        column: x => x.PostedByUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Vouchers_Vouchers_ReversedVoucherId",
                        column: x => x.ReversedVoucherId,
                        principalTable: "Vouchers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ProjectBudgetLines",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ProjectTagId = table.Column<int>(type: "INTEGER", nullable: false),
                    Category = table.Column<int>(type: "INTEGER", nullable: false),
                    ItemName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    PlannedQuantity = table.Column<decimal>(type: "TEXT", precision: 18, scale: 4, nullable: false),
                    PlannedUnitPrice = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                    PlannedAmount = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                    LockedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProjectBudgetLines", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ProjectBudgetLines_ProjectTags_ProjectTagId",
                        column: x => x.ProjectTagId,
                        principalTable: "ProjectTags",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "AssetRegisterItems",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    SpecOrSerial = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    Quantity = table.Column<int>(type: "INTEGER", nullable: false),
                    UnitCost = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                    State = table.Column<int>(type: "INTEGER", nullable: false),
                    PurchaseVoucherId = table.Column<int>(type: "INTEGER", nullable: false),
                    ProjectTagId = table.Column<int>(type: "INTEGER", nullable: true),
                    UsefulLifeMonths = table.Column<int>(type: "INTEGER", nullable: true),
                    ResidualValue = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                    AccumulatedDepreciation = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                    InServiceDate = table.Column<DateOnly>(type: "TEXT", nullable: true),
                    StateChangedVoucherId = table.Column<int>(type: "INTEGER", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AssetRegisterItems", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AssetRegisterItems_ProjectTags_ProjectTagId",
                        column: x => x.ProjectTagId,
                        principalTable: "ProjectTags",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AssetRegisterItems_Vouchers_PurchaseVoucherId",
                        column: x => x.PurchaseVoucherId,
                        principalTable: "Vouchers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AssetRegisterItems_Vouchers_StateChangedVoucherId",
                        column: x => x.StateChangedVoucherId,
                        principalTable: "Vouchers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PayrollSlips",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AccountingPeriod = table.Column<string>(type: "TEXT", maxLength: 7, nullable: false),
                    EmployeeUserId = table.Column<string>(type: "TEXT", maxLength: 255, nullable: true),
                    EmployeeName = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    GrossSalary = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                    SocialSecurityPersonal = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                    HousingFundPersonal = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                    IncomeTax = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                    NetSalary = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                    CompanySocialSecurity = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                    CompanyHousingFund = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                    CapitalizationSplitJson = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: false),
                    VoucherId = table.Column<int>(type: "INTEGER", nullable: true),
                    IssuedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PayrollSlips", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PayrollSlips_AspNetUsers_EmployeeUserId",
                        column: x => x.EmployeeUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PayrollSlips_Vouchers_VoucherId",
                        column: x => x.VoucherId,
                        principalTable: "Vouchers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "VoucherAttachments",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    VoucherId = table.Column<int>(type: "INTEGER", nullable: false),
                    FileName = table.Column<string>(type: "TEXT", maxLength: 260, nullable: false),
                    StoragePath = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false),
                    Sha256 = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Kind = table.Column<int>(type: "INTEGER", nullable: false),
                    UploadedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VoucherAttachments", x => x.Id);
                    table.ForeignKey(
                        name: "FK_VoucherAttachments_Vouchers_VoucherId",
                        column: x => x.VoucherId,
                        principalTable: "Vouchers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "VoucherEntries",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    VoucherId = table.Column<int>(type: "INTEGER", nullable: false),
                    LineNo = table.Column<int>(type: "INTEGER", nullable: false),
                    AccountId = table.Column<int>(type: "INTEGER", nullable: false),
                    Direction = table.Column<int>(type: "INTEGER", nullable: false),
                    Amount = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                    ProjectTagId = table.Column<int>(type: "INTEGER", nullable: true),
                    Counterparty = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    DueDate = table.Column<DateOnly>(type: "TEXT", nullable: true),
                    InvoiceNo = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    Memo = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VoucherEntries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_VoucherEntries_Accounts_AccountId",
                        column: x => x.AccountId,
                        principalTable: "Accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_VoucherEntries_ProjectTags_ProjectTagId",
                        column: x => x.ProjectTagId,
                        principalTable: "ProjectTags",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_VoucherEntries_Vouchers_VoucherId",
                        column: x => x.VoucherId,
                        principalTable: "Vouchers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ProjectBudgetRevisions",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ProjectBudgetLineId = table.Column<int>(type: "INTEGER", nullable: false),
                    EffectiveDate = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    DeltaAmount = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                    NewForecastUnitPrice = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: true),
                    Reason = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "TEXT", maxLength: 255, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProjectBudgetRevisions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ProjectBudgetRevisions_AspNetUsers_CreatedByUserId",
                        column: x => x.CreatedByUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ProjectBudgetRevisions_ProjectBudgetLines_ProjectBudgetLineId",
                        column: x => x.ProjectBudgetLineId,
                        principalTable: "ProjectBudgetLines",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AccountingPeriodLocks_ClosedByUserId",
                table: "AccountingPeriodLocks",
                column: "ClosedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_AccountingPeriodLocks_Period",
                table: "AccountingPeriodLocks",
                column: "Period",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Accounts_Code",
                table: "Accounts",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Accounts_ParentId",
                table: "Accounts",
                column: "ParentId");

            migrationBuilder.CreateIndex(
                name: "IX_AssetRegisterItems_ProjectTagId",
                table: "AssetRegisterItems",
                column: "ProjectTagId");

            migrationBuilder.CreateIndex(
                name: "IX_AssetRegisterItems_PurchaseVoucherId",
                table: "AssetRegisterItems",
                column: "PurchaseVoucherId");

            migrationBuilder.CreateIndex(
                name: "IX_AssetRegisterItems_State_ProjectTagId",
                table: "AssetRegisterItems",
                columns: new[] { "State", "ProjectTagId" });

            migrationBuilder.CreateIndex(
                name: "IX_AssetRegisterItems_StateChangedVoucherId",
                table: "AssetRegisterItems",
                column: "StateChangedVoucherId");

            migrationBuilder.CreateIndex(
                name: "IX_PayrollSlips_AccountingPeriod_EmployeeUserId",
                table: "PayrollSlips",
                columns: new[] { "AccountingPeriod", "EmployeeUserId" });

            migrationBuilder.CreateIndex(
                name: "IX_PayrollSlips_EmployeeUserId",
                table: "PayrollSlips",
                column: "EmployeeUserId");

            migrationBuilder.CreateIndex(
                name: "IX_PayrollSlips_VoucherId",
                table: "PayrollSlips",
                column: "VoucherId");

            migrationBuilder.CreateIndex(
                name: "IX_ProjectBudgetLines_ProjectTagId_Category",
                table: "ProjectBudgetLines",
                columns: new[] { "ProjectTagId", "Category" });

            migrationBuilder.CreateIndex(
                name: "IX_ProjectBudgetRevisions_CreatedByUserId",
                table: "ProjectBudgetRevisions",
                column: "CreatedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_ProjectBudgetRevisions_ProjectBudgetLineId_EffectiveDate",
                table: "ProjectBudgetRevisions",
                columns: new[] { "ProjectBudgetLineId", "EffectiveDate" });

            migrationBuilder.CreateIndex(
                name: "IX_ProjectTags_Code",
                table: "ProjectTags",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ProjectTags_ManagerUserId",
                table: "ProjectTags",
                column: "ManagerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_ProjectTags_Stage_IsArchived",
                table: "ProjectTags",
                columns: new[] { "Stage", "IsArchived" });

            migrationBuilder.CreateIndex(
                name: "IX_VoucherAttachments_Sha256",
                table: "VoucherAttachments",
                column: "Sha256");

            migrationBuilder.CreateIndex(
                name: "IX_VoucherAttachments_VoucherId",
                table: "VoucherAttachments",
                column: "VoucherId");

            migrationBuilder.CreateIndex(
                name: "IX_VoucherEntries_AccountId_ProjectTagId",
                table: "VoucherEntries",
                columns: new[] { "AccountId", "ProjectTagId" });

            migrationBuilder.CreateIndex(
                name: "IX_VoucherEntries_DueDate",
                table: "VoucherEntries",
                column: "DueDate");

            migrationBuilder.CreateIndex(
                name: "IX_VoucherEntries_InvoiceNo",
                table: "VoucherEntries",
                column: "InvoiceNo");

            migrationBuilder.CreateIndex(
                name: "IX_VoucherEntries_ProjectTagId",
                table: "VoucherEntries",
                column: "ProjectTagId");

            migrationBuilder.CreateIndex(
                name: "IX_VoucherEntries_VoucherId_LineNo",
                table: "VoucherEntries",
                columns: new[] { "VoucherId", "LineNo" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Vouchers_AccountingPeriod_Status",
                table: "Vouchers",
                columns: new[] { "AccountingPeriod", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_Vouchers_CreatedByUserId",
                table: "Vouchers",
                column: "CreatedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_Vouchers_PostedByUserId",
                table: "Vouchers",
                column: "PostedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_Vouchers_ReversedVoucherId",
                table: "Vouchers",
                column: "ReversedVoucherId");

            migrationBuilder.CreateIndex(
                name: "IX_Vouchers_WordNo",
                table: "Vouchers",
                column: "WordNo",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AccountingPeriodLocks");

            migrationBuilder.DropTable(
                name: "AssetRegisterItems");

            migrationBuilder.DropTable(
                name: "PayrollSlips");

            migrationBuilder.DropTable(
                name: "ProjectBudgetRevisions");

            migrationBuilder.DropTable(
                name: "VoucherAttachments");

            migrationBuilder.DropTable(
                name: "VoucherEntries");

            migrationBuilder.DropTable(
                name: "ProjectBudgetLines");

            migrationBuilder.DropTable(
                name: "Accounts");

            migrationBuilder.DropTable(
                name: "Vouchers");

            migrationBuilder.DropTable(
                name: "ProjectTags");
        }
    }
}
