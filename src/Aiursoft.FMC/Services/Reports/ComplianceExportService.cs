using System.Globalization;
using System.IO.Compression;
using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Services.FileStorage;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.Scanner.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.FMC.Services.Reports;

public class ComplianceExportService(
    TemplateDbContext db,
    TrialBalanceService trialBalanceService,
    StatutoryReportsService statutoryReports,
    StorageService storageService,
    FinanceMessageLocalizer? messageLocalizer = null) : IScopedDependency
{
    public async Task<byte[]> ExportComplianceWorkbookAsync(
        string startPeriod,
        string endPeriod,
        bool includeConfidentialPayroll,
        CancellationToken cancellationToken = default)
    {
        var start = StatutoryReportsService.NormalizePeriod(startPeriod);
        var end = StatutoryReportsService.NormalizePeriod(endPeriod);

        // Redact payroll personal details instead of omitting entries so Sheet 1 (Journal) reconciles 100% with Sheet 2-4
        var journal = await statutoryReports.GetVoucherJournalAsync(
            start,
            end,
            includeConfidentialPayroll,
            redactPayrollInsteadOfOmitting: true,
            cancellationToken: cancellationToken);
        var tb = await trialBalanceService.GetTrialBalanceAsync(end, cancellationToken);
        var income = await statutoryReports.GetIncomeStatementAsync(end, cancellationToken);
        var balanceSheet = await statutoryReports.GetBalanceSheetAsync(end, cancellationToken);

        string LineLabel(string code, string fallback) => messageLocalizer?.LocalizeReportLine(code) ?? fallback;

        // Sheet 1: Voucher Journal
        var journalRows = journal.Select(line => (IReadOnlyList<XlsxCell>)
        [
            new(line.VoucherDate),
            new(line.WordNo),
            new(line.Summary),
            new(line.AccountCode),
            new(line.AccountName),
            new(line.DebitAmount, IsNumeric: true),
            new(line.CreditAmount, IsNumeric: true),
            new(line.ProjectCode ?? string.Empty),
            new(line.Counterparty ?? string.Empty),
            new(line.InvoiceNo ?? string.Empty),
            new(line.AttachmentNames)
        ]).ToList();

        // Sheet 2: Trial Balance with explicit Ending Debit / Ending Credit columns and footer verification row
        var tbRows = tb.Rows.Select(r =>
        {
            var endDebit = r.NormalBalance == EntryDirection.Debit
                ? (r.EndingBalance >= 0 ? r.EndingBalance : 0m)
                : (r.EndingBalance < 0 ? -r.EndingBalance : 0m);
            var endCredit = r.NormalBalance == EntryDirection.Credit
                ? (r.EndingBalance >= 0 ? r.EndingBalance : 0m)
                : (r.EndingBalance < 0 ? -r.EndingBalance : 0m);
            return (IReadOnlyList<XlsxCell>)
            [
                new(r.AccountCode),
                new(r.AccountName),
                new(r.Category.ToString()),
                new(r.NormalBalance.ToString()),
                new(r.OpeningBalance, IsNumeric: true),
                new(r.PeriodDebit, IsNumeric: true),
                new(r.PeriodCredit, IsNumeric: true),
                new(endDebit, IsNumeric: true),
                new(endCredit, IsNumeric: true)
            ];
        }).ToList();
        tbRows.Add([
            new(messageLocalizer?.LabelTotal ?? "TOTAL"),
            new(tb.IsBalanced ? (messageLocalizer?.LabelBalanced ?? "BALANCED (OK)") : (messageLocalizer?.LabelOutOfBalance ?? "OUT OF BALANCE")),
            new(string.Empty),
            new(string.Empty),
            new(string.Empty),
            new(tb.TotalPeriodDebit, IsNumeric: true),
            new(tb.TotalPeriodCredit, IsNumeric: true),
            new(tb.TotalEndingDebit, IsNumeric: true),
            new(tb.TotalEndingCredit, IsNumeric: true)
        ]);

        // Sheet 3: Statutory Income Statement
        var incomeRows = income.Lines.Select(l => (IReadOnlyList<XlsxCell>)
        [
            new(l.Code),
            new(LineLabel(l.Code, l.LabelKey)),
            new(l.PeriodAmount, IsNumeric: true),
            new(l.YearToDateAmount, IsNumeric: true)
        ]).ToList();

        // Sheet 4: Statutory Balance Sheet
        var bsRows = new List<IReadOnlyList<XlsxCell>>();
        var assetLabel = messageLocalizer?.LabelAsset ?? "Asset";
        var liabilityLabel = messageLocalizer?.LabelLiability ?? "Liability";
        var equityLabel = messageLocalizer?.LabelEquity ?? "Equity";
        foreach (var l in balanceSheet.AssetLines)
        {
            bsRows.Add([new(assetLabel), new(l.Code), new(LineLabel(l.Code, l.LabelKey)), new(l.EndingBalance, IsNumeric: true)]);
        }
        foreach (var l in balanceSheet.LiabilityLines)
        {
            bsRows.Add([new(liabilityLabel), new(l.Code), new(LineLabel(l.Code, l.LabelKey)), new(l.EndingBalance, IsNumeric: true)]);
        }
        foreach (var l in balanceSheet.EquityLines)
        {
            bsRows.Add([new(equityLabel), new(l.Code), new(LineLabel(l.Code, l.LabelKey)), new(l.EndingBalance, IsNumeric: true)]);
        }
        bsRows.Add([
            new(messageLocalizer?.LabelCheck ?? "CHECK"),
            new("A=L+E"),
            new(balanceSheet.IsBalanced ? (messageLocalizer?.LabelBalanced ?? "BALANCED (OK)") : (messageLocalizer?.LabelOutOfBalance ?? "OUT OF BALANCE")),
            new(balanceSheet.TotalAssets - balanceSheet.TotalLiabilitiesAndEquity, IsNumeric: true)
        ]);

        return MinimalXlsxWriter.BuildWorkbook(
        [
            new XlsxSheet(
                messageLocalizer?.SheetVoucherJournal ?? "Voucher Journal",
                [
                    messageLocalizer?.HeaderDate ?? "Date",
                    messageLocalizer?.HeaderVoucherNo ?? "Voucher No.",
                    messageLocalizer?.HeaderSummary ?? "Summary",
                    messageLocalizer?.HeaderAccountCode ?? "Account Code",
                    messageLocalizer?.HeaderAccountName ?? "Account Name",
                    messageLocalizer?.HeaderDebit ?? "Debit",
                    messageLocalizer?.HeaderCredit ?? "Credit",
                    messageLocalizer?.HeaderProject ?? "Project",
                    messageLocalizer?.HeaderCounterparty ?? "Counterparty",
                    messageLocalizer?.HeaderInvoiceNo ?? "Invoice No.",
                    messageLocalizer?.HeaderAttachments ?? "Attachments"
                ],
                journalRows),
            new XlsxSheet(
                messageLocalizer?.SheetTrialBalance ?? "Trial Balance",
                [
                    messageLocalizer?.HeaderAccountCode ?? "Code",
                    messageLocalizer?.HeaderAccountName ?? "Account Name",
                    messageLocalizer?.HeaderCategory ?? "Category",
                    messageLocalizer?.HeaderNormal ?? "Normal",
                    messageLocalizer?.HeaderOpening ?? "Opening",
                    messageLocalizer?.HeaderPeriodDebit ?? "Period Debit",
                    messageLocalizer?.HeaderPeriodCredit ?? "Period Credit",
                    messageLocalizer?.HeaderEndingDebit ?? "Ending Debit",
                    messageLocalizer?.HeaderEndingCredit ?? "Ending Credit"
                ],
                tbRows),
            new XlsxSheet(
                messageLocalizer?.SheetIncomeStatement ?? "Income Statement",
                [
                    messageLocalizer?.HeaderAccountCode ?? "Code",
                    messageLocalizer?.HeaderLineItem ?? "Line Item",
                    messageLocalizer?.HeaderPeriodAmount(end) ?? $"Period ({end})",
                    messageLocalizer?.HeaderYtdAmount(end[..4]) ?? $"YTD ({end[..4]})"
                ],
                incomeRows),
            new XlsxSheet(
                messageLocalizer?.SheetBalanceSheet ?? "Balance Sheet",
                [
                    messageLocalizer?.HeaderSection ?? "Section",
                    messageLocalizer?.HeaderAccountCode ?? "Code",
                    messageLocalizer?.HeaderLineItem ?? "Line Item",
                    messageLocalizer?.HeaderEndingBalance(end) ?? $"Ending ({end})"
                ],
                bsRows)
        ]);
    }

    /// <summary>
    /// Exports original voucher attachments organized as YYYY-MM/&lt;VoucherWordNo&gt;/&lt;OriginalFileName&gt;.
    /// Strictly filters out confidential payroll voucher attachments when the caller lacks permission.
    /// </summary>
    public async Task<byte[]> ExportAttachmentsArchiveAsync(
        string startPeriod,
        string endPeriod,
        bool includeConfidentialPayroll,
        CancellationToken cancellationToken = default)
    {
        var start = StatutoryReportsService.NormalizePeriod(startPeriod);
        var end = StatutoryReportsService.NormalizePeriod(endPeriod);

        var query = db.Vouchers
            .Where(v => v.Status != VoucherStatus.Draft &&
                        string.Compare(v.AccountingPeriod, start) >= 0 &&
                        string.Compare(v.AccountingPeriod, end) <= 0 &&
                        v.Attachments.Any())
            .Include(v => v.ReversedVoucher)
            .Include(v => v.Entries)
                .ThenInclude(e => e.Account)
            .Include(v => v.Attachments)
            .AsQueryable();

        if (!includeConfidentialPayroll)
        {
            query = query.Where(v =>
                v.SourceType != VoucherSourceType.Payroll &&
                (v.ReversedVoucher == null || v.ReversedVoucher.SourceType != VoucherSourceType.Payroll) &&
                !v.Entries.Any(e => e.Account.Code.StartsWith(StandardAccountCodes.EmployeePayrollPayable)));
        }

        var vouchers = await query
            .OrderBy(v => v.AccountingPeriod)
            .ThenBy(v => v.WordNo)
            .ToListAsync(cancellationToken);

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var usedEntryPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in vouchers)
            {
                var safeWordNo = SanitizePathSegment(v.WordNo);
                foreach (var att in v.Attachments)
                {
                    string physicalPath;
                    try
                    {
                        physicalPath = storageService.GetFilePhysicalPath(att.StoragePath, isVault: true);
                    }
                    catch (ArgumentException)
                    {
                        continue;
                    }

                    if (!File.Exists(physicalPath))
                    {
                        continue;
                    }

                    var safeFileName = SanitizePathSegment(att.FileName);
                    var entryPath = $"{v.AccountingPeriod}/{safeWordNo}/{safeFileName}";
                    var suffix = 1;
                    while (!usedEntryPaths.Add(entryPath))
                    {
                        var ext = Path.GetExtension(safeFileName);
                        var stem = Path.GetFileNameWithoutExtension(safeFileName);
                        entryPath = $"{v.AccountingPeriod}/{safeWordNo}/{stem}_{suffix++.ToString(CultureInfo.InvariantCulture)}{ext}";
                    }

                    var zipEntry = zip.CreateEntry(entryPath, CompressionLevel.Optimal);
                    await using var entryStream = zipEntry.Open();
                    await using var fileStream = new FileStream(physicalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    await fileStream.CopyToAsync(entryStream, cancellationToken);
                }
            }
        }

        return ms.ToArray();
    }

    private static string SanitizePathSegment(string segment)
    {
        var name = Path.GetFileName(segment.Replace('\\', '/')).Trim();
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..")
        {
            return "file";
        }
        return name;
    }
}
