using System.Globalization;
using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.Scanner.Abstractions;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;

namespace Aiursoft.FMC.Services.Payroll;

public sealed record PayrollCapitalizationSplit(int ProjectTagId, decimal Ratio);

public sealed record CreatePayrollSlipRequest(
    string AccountingPeriod,
    string? EmployeeUserId,
    string EmployeeName,
    decimal GrossSalary,
    decimal SocialSecurityPersonal,
    decimal HousingFundPersonal,
    decimal IncomeTax,
    decimal CompanySocialSecurity,
    decimal CompanyHousingFund,
    string? CapitalizationSplitJson);

public class PayrollService(
    TemplateDbContext db,
    ChartOfAccountsSeeder coaSeeder,
    VoucherService voucherService) : IScopedDependency
{
    public async Task<PayrollSlip> CreateSlipAsync(
        CreatePayrollSlipRequest request,
        CancellationToken cancellationToken = default)
    {
        var period = StatutoryReportsService.NormalizePeriod(request.AccountingPeriod);
        var isClosed = await db.AccountingPeriodLocks
            .AnyAsync(p => p.Period == period && p.IsClosed, cancellationToken);
        if (isClosed)
        {
            throw new AccountingInvariantException("PeriodClosed",
                $"Accounting period {period} is closed and locked against new payroll slips.");
        }

        if (string.IsNullOrWhiteSpace(request.EmployeeName))
        {
            throw new AccountingInvariantException("EmployeeNameRequired", "Employee name is required.");
        }

        if (request.GrossSalary <= 0m ||
            request.SocialSecurityPersonal < 0m ||
            request.HousingFundPersonal < 0m ||
            request.IncomeTax < 0m ||
            request.CompanySocialSecurity < 0m ||
            request.CompanyHousingFund < 0m)
        {
            throw new AccountingInvariantException("InvalidPayrollAmounts", "Gross salary must be positive and deduction/benefit fields cannot be negative.");
        }

        var netSalary = decimal.Round(
            request.GrossSalary - request.SocialSecurityPersonal - request.HousingFundPersonal - request.IncomeTax,
            2,
            MidpointRounding.AwayFromZero);
        if (netSalary < 0m)
        {
            throw new AccountingInvariantException("NegativeNetSalary", "Deductions and income tax cannot exceed gross salary.");
        }

        var normalizedSplitJson = await ValidateAndNormalizeSplitsAsync(request.CapitalizationSplitJson, cancellationToken);

        var slip = new PayrollSlip
        {
            AccountingPeriod = period,
            EmployeeUserId = string.IsNullOrWhiteSpace(request.EmployeeUserId) ? null : request.EmployeeUserId.Trim(),
            EmployeeName = request.EmployeeName.Trim(),
            GrossSalary = decimal.Round(request.GrossSalary, 2, MidpointRounding.AwayFromZero),
            SocialSecurityPersonal = decimal.Round(request.SocialSecurityPersonal, 2, MidpointRounding.AwayFromZero),
            HousingFundPersonal = decimal.Round(request.HousingFundPersonal, 2, MidpointRounding.AwayFromZero),
            IncomeTax = decimal.Round(request.IncomeTax, 2, MidpointRounding.AwayFromZero),
            NetSalary = netSalary,
            CompanySocialSecurity = decimal.Round(request.CompanySocialSecurity, 2, MidpointRounding.AwayFromZero),
            CompanyHousingFund = decimal.Round(request.CompanyHousingFund, 2, MidpointRounding.AwayFromZero),
            CapitalizationSplitJson = normalizedSplitJson,
            VoucherId = null,
            IssuedAtUtc = null
        };

        db.PayrollSlips.Add(slip);
        await db.SaveChangesAsync(cancellationToken);
        return slip;
    }

    /// <summary>
    /// Template 3 (Accrual): Aggregates all unbooked PayrollSlips in the period into a single cross-project
    /// capitalized payroll accrual draft voucher without exposing individual salaries in project debit lines.
    /// </summary>
    public async Task<Voucher> GenerateAccrualVoucherDraftAsync(
        string period,
        string actorUserId,
        CancellationToken cancellationToken = default)
    {
        var normalized = StatutoryReportsService.NormalizePeriod(period);
        var unbooked = await db.PayrollSlips
            .Where(s => s.AccountingPeriod == normalized && s.VoucherId == null)
            .OrderBy(s => s.Id)
            .ToListAsync(cancellationToken);

        if (unbooked.Count == 0)
        {
            throw new AccountingInvariantException("NoUnbookedPayrollSlips", $"No unbooked payroll slips found for period {normalized}.");
        }

        var accounts = await coaSeeder.GetByCodesAsync(
            [
                StandardAccountCodes.ProjectFulfillmentCost,
                StandardAccountCodes.AdministrativeExpenses,
                StandardAccountCodes.EmployeePayrollPayable
            ],
            cancellationToken);

        var projectTotals = new Dictionary<int, decimal>();
        decimal adminTotal = 0m;
        decimal totalPayrollCost = 0m;

        foreach (var slip in unbooked)
        {
            var employerTotalCost = decimal.Round(
                slip.GrossSalary + slip.CompanySocialSecurity + slip.CompanyHousingFund,
                2,
                MidpointRounding.AwayFromZero);
            totalPayrollCost += employerTotalCost;

            var splits = ParseSplits(slip.CapitalizationSplitJson);
            if (splits.Count == 0)
            {
                adminTotal += employerTotalCost;
                continue;
            }

            // Allocate rounded shares and reconcile penny rounding variance so SUM(debits) strictly equals employerTotalCost
            var shares = new decimal[splits.Count];
            for (var i = 0; i < splits.Count; i++)
            {
                shares[i] = decimal.Round(employerTotalCost * splits[i].Ratio, 2, MidpointRounding.AwayFromZero);
            }

            var totalRatio = splits.Sum(s => s.Ratio);
            var rawSum = shares.Sum();
            decimal targetProjectSum;
            decimal adminRemainder;
            if (totalRatio >= 1m)
            {
                targetProjectSum = employerTotalCost;
                adminRemainder = 0m;
            }
            else if (rawSum > employerTotalCost)
            {
                targetProjectSum = employerTotalCost;
                adminRemainder = 0m;
            }
            else
            {
                targetProjectSum = rawSum;
                adminRemainder = decimal.Round(employerTotalCost - rawSum, 2, MidpointRounding.AwayFromZero);
            }

            var diff = decimal.Round(targetProjectSum - rawSum, 2, MidpointRounding.AwayFromZero);
            if (diff > 0m)
            {
                shares[^1] = decimal.Round(shares[^1] + diff, 2, MidpointRounding.AwayFromZero);
            }
            else if (diff < 0m)
            {
                var excess = -diff;
                while (excess > 0m)
                {
                    var maxIdx = -1;
                    var maxVal = 0m;
                    for (var i = 0; i < shares.Length; i++)
                    {
                        if (shares[i] > maxVal)
                        {
                            maxVal = shares[i];
                            maxIdx = i;
                        }
                    }
                    if (maxIdx < 0) break;
                    var deduct = Math.Min(shares[maxIdx], excess);
                    shares[maxIdx] = decimal.Round(shares[maxIdx] - deduct, 2, MidpointRounding.AwayFromZero);
                    excess = decimal.Round(excess - deduct, 2, MidpointRounding.AwayFromZero);
                }
            }

            for (var i = 0; i < splits.Count; i++)
            {
                if (shares[i] <= 0m) continue;
                projectTotals[splits[i].ProjectTagId] = projectTotals.GetValueOrDefault(splits[i].ProjectTagId) + shares[i];
            }

            if (adminRemainder > 0m)
            {
                adminTotal += adminRemainder;
            }
        }

        var entries = new List<VoucherEntryDraftInput>();
        foreach (var (projectId, amount) in projectTotals.OrderBy(kv => kv.Key))
        {
            entries.Add(new(
                accounts[StandardAccountCodes.ProjectFulfillmentCost].Id,
                EntryDirection.Debit,
                amount,
                ProjectTagId: projectId,
                Memo: $"Aggregated capitalized labor ({normalized})"));
        }

        if (adminTotal > 0m)
        {
            entries.Add(new(
                accounts[StandardAccountCodes.AdministrativeExpenses].Id,
                EntryDirection.Debit,
                adminTotal,
                Memo: $"Internal / unallocated payroll expense ({normalized})"));
        }

        entries.Add(new(
            accounts[StandardAccountCodes.EmployeePayrollPayable].Id,
            EntryDirection.Credit,
            totalPayrollCost,
            Memo: $"Accrued confidential payroll ({normalized}, {unbooked.Count} employee(s))"));

        var periodStart = DateOnly.ParseExact(normalized + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var periodEnd = periodStart.AddMonths(1).AddDays(-1);
        var draftResult = await voucherService.CreateDraftAsync(
            new CreateVoucherDraftRequest(
                periodEnd,
                $"Payroll accrual & project capitalization split ({normalized})",
                VoucherSourceType.Payroll,
                entries),
            actorUserId,
            cancellationToken);

        // IssuedAtUtc stays null while the accrual voucher is Draft; VoucherService.PostVoucherAsync sets IssuedAtUtc upon Posting.
        foreach (var slip in unbooked)
        {
            slip.VoucherId = draftResult.Voucher.Id;
        }
        await db.SaveChangesAsync(cancellationToken);

        return draftResult.Voucher;
    }

    /// <summary>
    /// Template 3 (Payout): Generates the bank disbursement + tax/social-security withholding draft for a period's accrued slips.
    /// Requires all slips in the period to be backed by a Posted accrual voucher and prevents duplicate payout drafts.
    /// </summary>
    public async Task<Voucher> GeneratePayoutVoucherDraftAsync(
        string period,
        DateOnly payDate,
        string actorUserId,
        CancellationToken cancellationToken = default)
    {
        var normalized = StatutoryReportsService.NormalizePeriod(period);
        var slips = await db.PayrollSlips
            .Include(s => s.Voucher)
            .Where(s => s.AccountingPeriod == normalized)
            .ToListAsync(cancellationToken);

        if (slips.Count == 0)
        {
            throw new AccountingInvariantException("NoPayrollSlips", $"No payroll slips found for period {normalized}.");
        }

        if (slips.Any(s => s.Voucher is null || s.Voucher.Status != VoucherStatus.Posted))
        {
            throw new AccountingInvariantException("PayrollNotAccruedOrPosted",
                $"All payroll slips for {normalized} must have a Posted accrual voucher before generating salary payout.");
        }

        var payoutMarker = $"[PayrollPayout:{normalized}]";
        var existingPayoutEntries = await db.VoucherEntries
            .Where(e => e.Voucher.SourceType == VoucherSourceType.Payroll &&
                        e.Voucher.Status != VoucherStatus.Reversed &&
                        e.Memo != null &&
                        e.Memo.Contains(payoutMarker))
            .Select(e => new { e.Account.Code, e.Direction, e.Amount })
            .ToListAsync(cancellationToken);

        var alreadyPaidGross = existingPayoutEntries
            .Where(e => StandardAccountCodes.IsPayrollPayable(e.Code) && e.Direction == EntryDirection.Debit)
            .Sum(e => e.Amount);
        var alreadyPaidNet = existingPayoutEntries
            .Where(e => StandardAccountCodes.IsCash(e.Code) && e.Direction == EntryDirection.Credit)
            .Sum(e => e.Amount);
        var alreadyWithheldTax = existingPayoutEntries
            .Where(e => StandardAccountCodes.Matches(e.Code, StandardAccountCodes.TaxesPayable) && e.Direction == EntryDirection.Credit)
            .Sum(e => e.Amount);
        var alreadyWithheldBenefits = existingPayoutEntries
            .Where(e => StandardAccountCodes.Matches(e.Code, StandardAccountCodes.OtherPayables) && e.Direction == EntryDirection.Credit)
            .Sum(e => e.Amount);

        var totalGross = decimal.Round(slips.Sum(s => s.GrossSalary) - alreadyPaidGross, 2, MidpointRounding.AwayFromZero);
        var totalNet = decimal.Round(slips.Sum(s => s.NetSalary) - alreadyPaidNet, 2, MidpointRounding.AwayFromZero);
        var totalIncomeTax = decimal.Round(slips.Sum(s => s.IncomeTax) - alreadyWithheldTax, 2, MidpointRounding.AwayFromZero);
        var totalPersonalBenefits = decimal.Round(slips.Sum(s => s.SocialSecurityPersonal + s.HousingFundPersonal) - alreadyWithheldBenefits, 2, MidpointRounding.AwayFromZero);

        if (totalGross <= 0m)
        {
            throw new AccountingInvariantException("DuplicatePayrollPayout",
                $"All accrued payroll slips for {normalized} have already been disbursed.");
        }

        var accounts = await coaSeeder.GetByCodesAsync(
            [
                StandardAccountCodes.EmployeePayrollPayable,
                StandardAccountCodes.Bank,
                StandardAccountCodes.PersonalIncomeTaxPayable,
                StandardAccountCodes.TaxesPayable,
                StandardAccountCodes.OtherPayables
            ],
            cancellationToken);
        var iitAcc = accounts.TryGetValue(StandardAccountCodes.PersonalIncomeTaxPayable, out var iit)
            ? iit
            : accounts[StandardAccountCodes.TaxesPayable];

        var entries = new List<VoucherEntryDraftInput>
        {
            new(accounts[StandardAccountCodes.EmployeePayrollPayable].Id, EntryDirection.Debit, totalGross, Memo: $"{payoutMarker} Payroll disbursement")
        };

        if (totalNet > 0m)
        {
            entries.Add(new(accounts[StandardAccountCodes.Bank].Id, EntryDirection.Credit, totalNet, Memo: $"{payoutMarker} Net salary bank transfer"));
        }
        if (totalIncomeTax > 0m)
        {
            entries.Add(new(iitAcc.Id, EntryDirection.Credit, totalIncomeTax, Memo: $"{payoutMarker} Withheld individual income tax"));
        }
        if (totalPersonalBenefits > 0m)
        {
            entries.Add(new(accounts[StandardAccountCodes.OtherPayables].Id, EntryDirection.Credit, totalPersonalBenefits, Memo: $"{payoutMarker} Withheld employee social security & housing fund"));
        }

        var draft = await voucherService.CreateDraftAsync(
            new CreateVoucherDraftRequest(
                payDate,
                $"Payroll net disbursement & withholdings ({normalized})",
                VoucherSourceType.Payroll,
                entries),
            actorUserId,
            cancellationToken);

        return draft.Voucher;
    }

    /// <summary>
    /// Template 3 (Social Security &amp; Housing Fund Remittance): Settles employer-side benefits accrued on 2211
    /// and employee-withheld benefits on 2241 via bank transfer, preventing permanent balances from stranding on 2211.
    /// </summary>
    public async Task<Voucher> GenerateBenefitsRemittanceDraftAsync(
        string period,
        DateOnly payDate,
        string actorUserId,
        CancellationToken cancellationToken = default)
    {
        var normalized = StatutoryReportsService.NormalizePeriod(period);
        var slips = await db.PayrollSlips
            .Include(s => s.Voucher)
            .Where(s => s.AccountingPeriod == normalized)
            .ToListAsync(cancellationToken);

        if (slips.Count == 0)
        {
            throw new AccountingInvariantException("NoPayrollSlips", $"No payroll slips found for period {normalized}.");
        }

        if (slips.Any(s => s.Voucher is null || s.Voucher.Status != VoucherStatus.Posted))
        {
            throw new AccountingInvariantException("PayrollNotAccruedOrPosted",
                $"All payroll slips for {normalized} must have a Posted accrual voucher before remitting social security and housing fund.");
        }

        var remittanceMarker = $"[PayrollBenefits:{normalized}]";
        var existingRemittanceEntries = await db.VoucherEntries
            .Where(e => e.Voucher.SourceType == VoucherSourceType.Payroll &&
                        e.Voucher.Status != VoucherStatus.Reversed &&
                        e.Memo != null &&
                        e.Memo.Contains(remittanceMarker))
            .Select(e => new { e.Account.Code, e.Direction, e.Amount })
            .ToListAsync(cancellationToken);

        var alreadyRemittedCompany = existingRemittanceEntries
            .Where(e => StandardAccountCodes.IsPayrollPayable(e.Code) && e.Direction == EntryDirection.Debit)
            .Sum(e => e.Amount);
        var alreadyRemittedPersonal = existingRemittanceEntries
            .Where(e => StandardAccountCodes.Matches(e.Code, StandardAccountCodes.OtherPayables) && e.Direction == EntryDirection.Debit)
            .Sum(e => e.Amount);

        var totalExpectedCompany = slips.Sum(s => s.CompanySocialSecurity + s.CompanyHousingFund);
        var totalExpectedPersonal = slips.Sum(s => s.SocialSecurityPersonal + s.HousingFundPersonal);
        if (totalExpectedCompany + totalExpectedPersonal <= 0m)
        {
            throw new AccountingInvariantException("NoBenefitsDue", $"No social security or housing fund amounts are due for {normalized}.");
        }

        var companyBenefits = decimal.Round(totalExpectedCompany - alreadyRemittedCompany, 2, MidpointRounding.AwayFromZero);
        var personalBenefits = decimal.Round(totalExpectedPersonal - alreadyRemittedPersonal, 2, MidpointRounding.AwayFromZero);
        var totalRemittance = decimal.Round(companyBenefits + personalBenefits, 2, MidpointRounding.AwayFromZero);
        if (totalRemittance <= 0m)
        {
            throw new AccountingInvariantException("DuplicateBenefitsRemittance",
                $"All social security & housing fund amounts for {normalized} have already been remitted.");
        }

        var accounts = await coaSeeder.GetByCodesAsync(
            [
                StandardAccountCodes.EmployeePayrollPayable,
                StandardAccountCodes.OtherPayables,
                StandardAccountCodes.Bank
            ],
            cancellationToken);

        var entries = new List<VoucherEntryDraftInput>();
        if (companyBenefits > 0m)
        {
            entries.Add(new(accounts[StandardAccountCodes.EmployeePayrollPayable].Id, EntryDirection.Debit, companyBenefits, Memo: $"{remittanceMarker} Employer social security & housing fund"));
        }
        if (personalBenefits > 0m)
        {
            entries.Add(new(accounts[StandardAccountCodes.OtherPayables].Id, EntryDirection.Debit, personalBenefits, Memo: $"{remittanceMarker} Employee withheld social security & housing fund"));
        }
        entries.Add(new(accounts[StandardAccountCodes.Bank].Id, EntryDirection.Credit, totalRemittance, Memo: $"{remittanceMarker} Bank remittance to tax/benefit bureaus"));

        var draft = await voucherService.CreateDraftAsync(
            new CreateVoucherDraftRequest(
                payDate,
                $"Social security & housing fund remittance ({normalized})",
                VoucherSourceType.Payroll,
                entries),
            actorUserId,
            cancellationToken);

        return draft.Voucher;
    }

    public async Task<IReadOnlyList<PayrollSlip>> ListAllSlipsAsync(
        string? period = null,
        CancellationToken cancellationToken = default)
    {
        var query = db.PayrollSlips
            .Include(s => s.EmployeeUser)
            .Include(s => s.Voucher)
            .AsQueryable();

        if (!string.IsNullOrWhiteSpace(period))
        {
            var normalized = StatutoryReportsService.NormalizePeriod(period);
            query = query.Where(s => s.AccountingPeriod == normalized);
        }

        return await query
            .OrderByDescending(s => s.AccountingPeriod)
            .ThenBy(s => s.EmployeeName)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PayrollSlip>> ListMySlipsAsync(
        string employeeUserId,
        CancellationToken cancellationToken = default)
    {
        // Employees only see officially issued (posted) payroll slips, never unapproved drafts
        return await db.PayrollSlips
            .Where(s => s.EmployeeUserId == employeeUserId && s.IssuedAtUtc != null)
            .OrderByDescending(s => s.AccountingPeriod)
            .ThenByDescending(s => s.Id)
            .ToListAsync(cancellationToken);
    }

    private async Task<string> ValidateAndNormalizeSplitsAsync(string? rawJson, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return "[]";
        }

        var splits = ParseSplits(rawJson);
        if (splits.Count == 0)
        {
            return "[]";
        }

        decimal totalRatio = 0m;
        var projectIds = new HashSet<int>();
        foreach (var split in splits)
        {
            if (split.ProjectTagId <= 0 || split.Ratio <= 0m || split.Ratio > 1m)
            {
                throw new AccountingInvariantException("InvalidCapitalizationSplit",
                    "Each capitalization split must have a valid ProjectTagId and a ratio strictly between 0 and 1.");
            }
            if (!projectIds.Add(split.ProjectTagId))
            {
                throw new AccountingInvariantException("DuplicateSplitProject", "Duplicate ProjectTagId in capitalization split.");
            }
            totalRatio += split.Ratio;
        }

        if (totalRatio > 1.0m)
        {
            throw new AccountingInvariantException("CapitalizationRatioExceeded",
                $"Total capitalization split ratio ({totalRatio:0.####}) cannot exceed 1.0.");
        }

        var validCount = await db.ProjectTags.CountAsync(p => projectIds.Contains(p.Id), cancellationToken);
        if (validCount != projectIds.Count)
        {
            throw new AccountingInvariantException("InvalidProjectTag", "One or more projectTagId values in CapitalizationSplitJson do not exist.");
        }

        return JsonConvert.SerializeObject(splits);
    }

    private static List<PayrollCapitalizationSplit> ParseSplits(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return [];
        }

        try
        {
            return JsonConvert.DeserializeObject<List<PayrollCapitalizationSplit>>(rawJson) ?? [];
        }
        catch (JsonException)
        {
            throw new AccountingInvariantException("InvalidCapitalizationSplitJson",
                "CapitalizationSplitJson must be a valid JSON array like [{\"projectTagId\":1,\"ratio\":0.6}].");
        }
    }
}
