# FMC v1 Architecture & Technical Specification (Occam's Razor Edition)

- **Project**: Aiursoft FMC (Finance Management for China)
- **Stack**: .NET 10 / ASP.NET Core / EF Core (`Aiursoft.FMC.Entities`, `MySql` / `Sqlite` / `InMemory`) / OIDC or Local Auth
- **Scope**: Standalone double-entry accounting & project profitability web application aligned with China's *Accounting Standards for Small Enterprises* (`《小企业会计准则》`), featuring an AI Agent conversational frontend backed by a strict traditional accounting ledger core.

---

## 1. Core Principles & System Boundaries

1. **Single-Entity Accounting Focus**: FMC is a standalone accounting system focused strictly on financial bookkeeping, project profitability analysis, payroll slips, and statutory compliance exports. It intentionally does **not** couple with HR leave management, general office administration, or unrelated business systems.
2. **Single Source of Truth**: Statutory financial reports, single-project gross margin, accounts receivable / cash flow tracking, inventory & fixed-asset ledgers, budget-vs-actual variance analysis, company cash runway, and compliance exports are **all derived from the same accrual-basis double-entry voucher ledger**. Never maintain two disconnected ledgers.
3. **Occam's Razor (Anti-Heavy-ERP)**: Do **not** build heavyweight legacy ERP document chains (no lock-table document sequence frameworks or dozens of redundant document tables such as project-initiation forms, purchase requisitions, invoice forms, or installment receipt tables). The entire domain core fits into **9 business tables + 1 period-lock table**.
4. **Conversational Frontend + Strict Ledger Core**: Primary daily interaction is through an **AI Agent chat interface** (natural language / receipt image → structured slot-filling follow-up → draft voucher → accountant review & posting; natural-language queries across all three views), while the underlying database enforces immutable, mathematically balanced accounting invariants.
5. **Monetary Precision**: Store all monetary amounts as `decimal(18, 2)` (never `float` or `double`). Every voucher entry amount is strictly `> 0`; debit vs. credit direction is represented explicitly via `EntryDirection { Debit, Credit }`, never via signed amounts.

---

## 2. Minimal Domain Data Model (9 Business Tables + 1 Lock Table)

```mermaid
erDiagram
    Account ||--o{ Account : "ParentId"
    Account ||--o{ VoucherEntry : "AccountId"
    Voucher ||--|{ VoucherEntry : "VoucherId"
    Voucher ||--o{ VoucherAttachment : "VoucherId"
    ProjectTag ||--o{ VoucherEntry : "ProjectTagId (optional)"
    ProjectTag ||--o{ ProjectBudgetLine : "ProjectTagId"
    ProjectBudgetLine ||--o{ ProjectBudgetRevision : "ProjectBudgetLineId"
    Voucher ||--o{ AssetRegisterItem : "PurchaseVoucherId"
    ProjectTag ||--o{ AssetRegisterItem : "ProjectTagId (optional)"
    Voucher ||--o{ PayrollSlip : "VoucherId (optional)"
```

### A. Double-Entry Ledger Core (4 Tables — Single Source of Truth)

| Entity | Core Columns | Purpose & Constraints |
| --- | --- | --- |
| **`Account`** (会计科目) | `Id`, `Code` (unique, e.g. `1002`), `Name`, `Category` (`Asset` / `Liability` / `Equity` / `Cost` / `Revenue` / `Expense`), `NormalBalance` (`Debit` / `Credit`), `ParentId`?, `IsEnabled`, `IsSystemPreset`, `AllowNegativeBalance` (default `false`) | Pre-seeded with standard *Accounting Standards for Small Enterprises* (`《小企业会计准则》`) accounts; `AllowNegativeBalance = false` natively blocks over-amortization and negative inventory. |
| **`Voucher`** (记账凭证头) | `Id`, `AccountingPeriod` (`YYYY-MM`), `VoucherDate` (`DateOnly`), `WordNo` (unique, e.g. `记-202612-0001`), `Summary`, `Status` (`Draft` / `Posted` / `Reversed`), `SourceType` (`Manual` / `AiDraft` / `Depreciation` / `Payroll` / `Reversal`), `ReversedVoucherId`?, `CreatedByUserId`, `PostedByUserId`?, `PostedAtUtc`?, `CreatedAtUtc` | Immutable once `Posted` (no destructive `UPDATE` or `DELETE`); corrections are always performed via a paired reversing voucher (`Reversal`) for full auditability. |
| **`VoucherEntry`** (多借多贷分录行) | `Id`, `VoucherId`, `LineNo`, `AccountId`, `Direction` (`Debit` / `Credit`), `Amount` (`decimal(18,2) > 0`), `ProjectTagId`?, `Counterparty`?, `DueDate`? (`DateOnly`), `InvoiceNo`?, `Memo`? | **Line-level `ProjectTagId`** natively supports multi-project payroll and split reimbursements within a single voucher; `Counterparty`, `DueDate`, and `InvoiceNo` support AR aging and invoicing tracking without separate ERP tables. |
| **`VoucherAttachment`** (原始凭证附件) | `Id`, `VoucherId`, `FileName`, `StoragePath` (Vault), `Sha256`, `Kind` (`Invoice` / `BankSlip` / `Contract` / `Receipt` / `Other`), `UploadedAtUtc` | Stores original invoices, contracts, and bank slips per voucher for audit and tax readiness. |

### B. Lead-to-Project Dimensional Tags & Three-Layer Budget Model (3 Tables — Zero Ledger Pollution)

| Entity | Core Columns | Purpose & Constraints |
| --- | --- | --- |
| **`ProjectTag`** (彩色维度卡片) | `Id`, `Code` (unique), `Name`, `ColorHex`, `Stage` (`Lead` / `Won` / `Completed` / `Lost` / `Internal`), `CustomerName`?, `ExternalContractNo`?, `ManagerUserId`?, `ContractAmount`?, **`SpendingCap`?** (independent soft spending alert threshold), `IsArchived`, `CreatedAtUtc` | **Can be created as early as initial customer contact (`Lead` stage)**, completely decoupled from statutory account classification. `ManagerUserId` supports PM ownership filtering and `ExternalContractNo` records signed external contract references. `SpendingCap` triggers high-visibility alerts & human review, **never hard-blocking legitimate expense recording**. |
| **`ProjectBudgetLine`** (原始预算参考线) | `Id`, `ProjectTagId`, `Category` (`Hardware` / `Labor` / `Travel` / `Outsource` / `Other`), `ItemName`, `PlannedQuantity`, `PlannedUnitPrice`, `PlannedAmount`, `LockedAtUtc`? | **Immutable once locked** (`LockedAtUtc != null`); serves as the permanent baseline for post-project budget-vs-actual variance analysis. |
| **`ProjectBudgetRevision`** (面向未来预测修订) | `Id`, `ProjectBudgetLineId`, `EffectiveDate` (`DateOnly`), `DeltaAmount`, `NewForecastUnitPrice`?, `Reason`, `CreatedByUserId`, `CreatedAtUtc` | Append-only forward-looking forecast adjustments for **future** scope changes or pre-purchase price shifts; never retroactively alters past overruns. |

### C. Hardware Lifecycle Register, Confidential Payroll Slips & Period Locking (3 Auxiliary Tables)

| Entity | Core Columns | Purpose & Constraints |
| --- | --- | --- |
| **`AssetRegisterItem`** (库存与固定资产卡片) | `Id`, `Name`, `SpecOrSerial`?, `Quantity`, `UnitCost`, `State` (`InInventory` / `DeliveredToProject` / `FixedAsset` / `Disposed`), `PurchaseVoucherId`, `ProjectTagId`?, `UsefulLifeMonths`?, `ResidualValue`, `AccumulatedDepreciation`, `InServiceDate`?, `StateChangedVoucherId`? | Captures explicit hardware intended purpose (`用途`); enforces a strict one-way lifecycle driving COGS transfer and monthly fixed-asset depreciation. |
| **`PayrollSlip`** (机密工资条) | `Id`, `AccountingPeriod` (`YYYY-MM`), `EmployeeUserId`?, `EmployeeName`, `GrossSalary`, `SocialSecurityPersonal`, `HousingFundPersonal`, `IncomeTax`, `NetSalary`, `CompanySocialSecurity`, `CompanyHousingFund`, `CapitalizationSplitJson`, `VoucherId`?, `IssuedAtUtc`? | Generates confidential employee payroll slips and lets the accountant generate multi-line capitalized salary vouchers via `CapitalizationSplitJson` (e.g. `[{"projectTagId": 1, "ratio": 0.6}]`). |
| **`AccountingPeriodLock`** (期间锁账) | `Id`, `Period` (`YYYY-MM`, unique), `IsClosed`, `ClosedByUserId`?, `ClosedAtUtc`?, `ReopenedByUserId`?, `ReopenedAtUtc`?, `ReopenReason`? | Locks closed monthly periods to prevent accidental edits or backdated postings into filed tax periods, and records full audit metadata if a closed period is reopened. |

---

## 3. Seven Code-Enforced Accounting Invariants

1. **Strict Debit/Credit Balance on Posting**: Transitioning `Draft → Posted` must verify inside a single DB transaction: `SUM(Debit) == SUM(Credit)`, `SUM(Debit) > 0`, `Entries.Count >= 2`, and every `Amount > 0`.
2. **Posted Immutability**: Once `Status == Posted`, no mutation of amounts, accounts, dates, or entries and no deletion are permitted. Corrections must invoke `ReverseVoucher(id)` to create a linked reversing voucher.
3. **Closed-Period Guard**: Any create, post, or reversal targeting a period with `AccountingPeriodLock.IsClosed == true` is rejected.
4. **Negative-Balance / Over-Amortization Prevention**: Before posting against `AllowNegativeBalance == false` accounts or asset registers, validate that cumulative depreciation/amortization never exceeds `OriginalCost - ResidualValue` and inventory deductions never exceed on-hand quantity.
5. **Tag-vs-Account Decoupling**: Entries tagged with `Lead` or `Lost` `ProjectTag` values are allowed for commercial/sales funnel tracking, while statutory posting defaults to period expenses (e.g., `5601 销售费用`) rather than project cost. Employee reimbursements are recorded and paid promptly upon valid receipts; pending classifications are settled at period-end.
6. **One-Way Hardware Lifecycle**:
   - Permitted transitions only: `InInventory → DeliveredToProject` (COGS) or `InInventory → FixedAsset → Disposed` (internal self-use & depreciation).
   - **Forbidden in code**: depreciating `InInventory` items, or transitioning `FixedAsset → DeliveredToProject` for ordinary resale.
7. **Strict Payroll Confidentiality (RBAC)**: `PayrollSlip` records and individual `2211 应付职工薪酬` entry lines are visible only to Finance Admins, Executive roles, and the employee viewing their own slip. Project views expose only aggregated project labor totals and must never allow inferring individual salaries.

---

## 4. Preset Minimal Chart of Accounts (`《小企业会计准则》`, 37 Core Accounts incl. Tax & Entertainment Sub-Accounts)

> Deployments can import their existing accounting software's Chart of Accounts or start directly from this 37-account baseline (31 top-level accounts + 4 statutory `2221` tax sub-accounts + 2 statutory business-entertainment sub-accounts `560101`/`560201` for CIT tax-deduction reconciliation) and extend via `/Accounts/Index`.

| Category | Code | Account Name | Normal Balance | Typical Usage |
| --- | --- | --- | --- | --- |
| **Asset** | `1001` | 库存现金 | Debit | Petty cash on hand |
| **Asset** | `1002` | 银行存款 | Debit | Corporate bank accounts (cash runway base) |
| **Asset** | `1122` | 应收账款 | Debit | Earned revenue awaiting customer settlement (project milestones, payment processors) |
| **Asset** | `1123` | 预付账款 | Debit | Upfront supplier prepayments & prepaid expenses with amortization term ≤ 1 year |
| **Asset** | `1221` | 其他应收款 | Debit | Employee advances, deposits, refundable receivables |
| **Asset** | `1405` | 库存商品 | Debit | Hardware held for resale / unassigned / returned to stock (not depreciated) |
| **Asset** | `1601` | 固定资产 | Debit | Self-use laptops, servers, and office equipment at original cost |
| **Asset** | `1602` | 累计折旧 | Credit | Contra-asset tracking monthly fixed-asset depreciation (blocks over-depreciation) |
| **Asset** | `1606` | 固定资产清理 | Debit | Statutory liquidation clearing account for fixed-asset disposal (Article 34) |
| **Asset** | `1701` | 无形资产 | Debit | Software copyrights and purchased licenses at original cost |
| **Asset** | `1702` | 累计摊销 | Credit | Contra-asset tracking monthly amortization (blocks negative net value) |
| **Asset** | `1801` | 长期待摊费用 | Debit | Multi-period deferred expenses with amortization term strictly > 1 year (Article 43) |
| **Liability** | `2202` | 应付账款 | Credit | Unpaid supplier / subcontractor invoices |
| **Liability** | `2203` | 预收账款 | Credit | Customer upfront deposits prior to delivery / revenue recognition |
| **Liability** | `2211` | 应付职工薪酬 | Credit | Accrued & disbursed payroll (RBAC-isolated) |
| **Liability** | `2221` | 应交税费 | Credit | VAT (input/output per taxpayer status), individual income tax, corporate income tax |
| **Liability** | `2241` | 其他应付款 | Credit | Pending employee reimbursements, withheld social insurance & housing fund |
| **Equity** | `3001` | 实收资本 | Credit | Paid-in shareholder capital |
| **Equity** | `3103` | 本年利润 | Credit | Current-year profit & loss closing account |
| **Equity** | `3104` | 利润分配 | Credit | Retained earnings / profit distribution |
| **Cost** | `4001` | 生产成本（项目履约成本） | Debit | Work-in-progress project costs & capitalized labor (configurable to `4101 劳务成本`) |
| **P&L** | `5001` | 主营业务收入 | Credit | Primary project delivery / software service revenue (accrual basis) |
| **P&L** | `5051` | 其他业务收入 | Credit | Secondary non-core operating revenue |
| **P&L** | `5301` | 营业外收入 | Credit | Non-operating income (including net fixed-asset disposal gains) |
| **P&L** | `5401` | 主营业务成本 | Debit | Recognized project cost & delivered hardware COGS |
| **P&L** | `5403` | 税金及附加 | Debit | Stamp duty, urban construction tax, education surcharges |
| **P&L** | `5601` | 销售费用 | Debit | Pre-sales hospitality, travel, marketing (accepts `Lead`/`Lost` project tags) |
| **P&L** | `5602` | 管理费用 | Debit | Office ops, rent amortization, depreciation, non-billable internal R&D labor |
| **P&L** | `5603` | 财务费用 | Debit | Bank fees (debit) and interest income offset (credit) |
| **P&L** | `5711` | 营业外支出 | Debit | Non-operating expenses (including net fixed-asset disposal losses, penalties) |
| **P&L** | `5801` | 所得税费用 | Debit | Corporate income tax expense |

---

## 5. Standard Multi-Line Voucher Templates (9 Core Templates)

1. **Project Delivery Revenue Recognition (Accrual Basis, Prior to Cash Receipt)**
   - `Dr 1122 应收账款` (`ProjectTag`, `Counterparty`, `DueDate`, `InvoiceNo`)
   - `Cr 5001 主营业务收入` (`ProjectTag`) *(plus `Cr 2221 应交税费-应交增值税(销项税额)` when applicable to taxpayer status)*
2. **Customer Payment Collection**
   - `Dr 1002 银行存款` (`ProjectTag`)
   - `Cr 1122 应收账款` (`ProjectTag`, `Counterparty`)
3. **Cross-Project Payroll with Capitalization Split (e.g. 60% Client Project, 40% Internal Ops)**
   - Accrual: `Dr 4001 项目履约成本 [Project A]` (60%) + `Dr 5602 管理费用 [Internal]` (40%) / `Cr 2211 应付职工薪酬` (100%)
   - Payout: `Dr 2211 应付职工薪酬` / `Cr 1002 银行存款` + `Cr 2221 个税` + `Cr 2241 个人社保公积金`
4. **Pre-Sales Hospitality / Travel Immediate Reimbursement (Lead Stage)**
   - `Dr 5601 销售费用 [Lead-ProjectTag]` / `Cr 1002 银行存款`
   - Recorded immediately upon receipt; counted as period expense in statutory P&L while visible under lead-acquisition spend in Project View.
5. **Prepaid Office Rent Monthly Amortization (Non-Cash Accrual Entry, Article 43)**
   - Upfront payment: `Dr 1123 预付账款` (lease term ≤ 1 year) or `Dr 1801 长期待摊费用` (strictly > 1 year) / `Cr 1002 银行存款`
   - Monthly schedule: `Dr 5602 管理费用` / `Cr 1123 预付账款` (or `Cr 1801 长期待摊费用`) (`PrepaidRent / Months`)
6. **Hardware Purchased into Inventory → Delivered to Client Project**
   - Purchase: `Dr 1405 库存商品` / `Cr 1002 银行存款` + `AssetRegisterItem(State = InInventory)` (zero depreciation)
   - Client delivery: `Dr 5401 主营业务成本 [ProjectTag]` / `Cr 1405 库存商品` (`State → DeliveredToProject`)
7. **Inventory Hardware One-Way Transfer to Self-Use Fixed Asset + Monthly Depreciation**
   - Transfer: `Dr 1601 固定资产` / `Cr 1405 库存商品` (`State → FixedAsset`, setting `UsefulLifeMonths` & `InServiceDate`)
   - Monthly depreciation (starting the month after capitalization): `Dr 5602 管理费用` / `Cr 1602 累计折旧`
8. **Procurement Unit-Price Variance Alert (Actual Purchase Exceeds Planned Budget)**
   - Record actual draft voucher normally (**never block valid booking**);
   - Compare actual unit/total cost against `ProjectBudgetLine + ProjectBudgetRevision` and emit a procurement anomaly alert whenever variance exceeds threshold (e.g. `> 5%` or total line overrun) for commercial & executive review.
9. **Supplier Prepayment → Receipt / Invoice Offset → Final Payable Settlement**
   - Prepayment: `Dr 1123 预付账款 [ProjectTag, Counterparty]` / `Cr 1002 银行存款`
   - Acceptance / Invoice offset: `Dr 1405 库存商品` or `4001 项目履约成本 [ProjectTag]` / `Cr 1123 预付账款` + `Cr 2202 应付账款 [DueDate, InvoiceNo]`
   - Final payout: `Dr 2202 应付账款 [ProjectTag, Counterparty]` / `Cr 1002 银行存款`
   - Duplicate attachment `Sha256` and duplicate `InvoiceNo` across non-reversed vouchers emit explicit compliance warnings during draft creation and review.

---

## 6. Three Unified Views from One Ledger

| View | Target Audience | Query Semantics (Strictly `Voucher.Status == Posted`) |
| --- | --- | --- |
| **1. Statutory & Profit View** | Accountant, Auditors, Tax Filing | Trial Balance (`SUM(Debit) == SUM(Credit)`), Account Balance Sheet (`科目余额表`), Income Statement (`利润表`), Balance Sheet (`资产负债表`), Chronological Voucher Journal. |
| **2. Project Operations, Cash Flow & AR View** | Project & Commercial Managers | Scoped by `ProjectTag`: contract value, Initial Baseline vs. Forecast Revision vs. Actuals (variance highlights), procurement anomaly alerts, invoiced total (`InvoiceNo != null`), project cash in/out, unpaid & **overdue receivables** (`1122` net debit with `DueDate < Today`), plus `Lead`/`Lost` acquisition spend review. |
| **3. Executive Decision View** | CEO / Leadership | Available cash (`1001 + 1002` ending debit balance), trailing 3-month average net burn & **Cash Runway (months)**, company net profit vs. per-project contribution margin vs. unallocated overhead, upcoming receivable maturity schedule. |

---

## 7. AI Agent Interaction & Safety Guardrails

1. **Draft-Only & User-Approved Write Boundary**: AI Agent write tools cover full project/budget setup (`create_project_tag`, `update_project_tag`, `add_project_budget_line`, `lock_project_budget_baseline`, `create_budget_revision_draft`), draft voucher lifecycle & COGS carry-forward (`create_voucher_draft`, `update_voucher_draft`, `delete_voucher_draft`, `create_project_cogs_carry_forward_draft`), and hardware asset lifecycle drafts (`register_asset_draft`, `deliver_asset_to_project_draft`, `capitalize_asset_to_fixed_asset_draft`, `dispose_fixed_asset_draft`), with **every database-mutating tool requiring explicit checkpointed user approval** before execution. The AI Agent is **strictly forbidden** from directly posting (`Post`), locking/reopening accounting periods (`ClosePeriod` / `ReopenPeriod`), reversing vouchers (`Reverse`), or accessing confidential payroll slips. All ledger drafts flow through the human accountant review queue.
2. **Structured Slot-Filling Prompts**:
   - **Hardware / Equipment Purchases**: Must ask and capture intended purpose (`InInventory` vs. `FixedAsset` vs. `Project-Dedicated`), then run a budget comparison check for procurement anomalies.
   - **Meals / Travel / Reimbursements**: Ask whether tied to an active `Lead`/`Won` `ProjectTag` and create an immediate reimbursement draft upon receipt.
   - **Collections / Invoicing**: Ask for customer and `ProjectTag` to link against open `1122 应收账款` entries and `InvoiceNo`.
3. **Deterministic Read Tools + RBAC**: Expose deterministic SQL-backed read tools (`query_project_portfolio`, `query_project_summary`, `query_open_balances`, `query_budget_variance`, `query_cash_runway`, `query_trial_balance`, `query_vouchers`, `list_accounts_and_assets`, `query_accounting_regulations`) so LLMs never perform mental arithmetic on ledger figures, and enforce role-based stripping of individual payroll details.

---

## 8. Compliance Export Package (Audit & Tax Filing)

One-click export per accounting period (month / quarter / year) in standard **Excel (`.xlsx`)** + attachment archive:
1. **Voucher Journal (`.xlsx`)**: date, word/number, summary, account code & name, debit, credit, project tag, counterparty, invoice number, attachment filename index.
2. **Trial Balance / Account Balance Sheet (`.xlsx`)**: opening balance, period debit, period credit, ending balance, with an explicit footer balance verification row.
3. **Statutory Balance Sheet & Income Statement (`.xlsx`)**: *Accounting Standards for Small Enterprises* layout.
4. **Original Attachment Archive (`.zip`)**: organized as `YYYY-MM/<VoucherWordNo>/<OriginalFileName>` for external audit, tax inspection, and investor due diligence.

---

## 9. Phased Milestones & Deployment-Time Accounting Decisions

### Delivery Phases
- **v1.0 (Core Ledger MVP)**: `Account`, `Voucher`, `VoucherEntry`, `VoucherAttachment`, `ProjectTag`, `AccountingPeriodLock`, all 7 hard invariants, Trial Balance / Account Balance / Project View, and AI Agent draft creation + read-only Q&A.
- **v1.1 (Budgeting, Assets & Compliance Export)**: `ProjectBudgetLine`, `ProjectBudgetRevision`, `SpendingCap` + procurement anomaly alerts, `AssetRegisterItem` + scheduled monthly depreciation job, CEO Runway view, and `.xlsx` / `.zip` compliance export package.
- **v1.2 (Payroll Slips)**: `PayrollSlip` RBAC-isolated module + one-click capitalization split voucher generation.

### Accounting Parameters to Confirm Before Encoding Tax & Depreciation Rules
1. **Chart of Accounts Alignment**: Import existing entity accounts or confirm the 37-account baseline in Section 4.
2. **Taxpayer Status & VAT Rules**: Confirm entity taxpayer classification (**Small-Scale Taxpayer `小规模纳税人`** vs. **General Taxpayer `一般纳税人`**) and verify statutory input/output VAT deduction rules for sales invoicing, inventory, self-use fixed assets, and employee welfare before implementing tax-line automation.
3. **WIP Project Cost Account**: Confirm whether active project cost accumulation uses `4001 生产成本` or `4101 劳务成本` and period-end carry-forward convention.
4. **Fixed-Asset Depreciation Policy**: Confirm standard useful life (e.g., 36 months for electronics), salvage value rate (`0%` or `5%`), and start-month rule (month following capitalization).
