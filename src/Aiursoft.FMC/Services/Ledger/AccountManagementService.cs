using Aiursoft.FMC.Entities;
using Aiursoft.Scanner.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.FMC.Services.Ledger;

public sealed record CreateSubAccountRequest(
    string Code,
    string Name,
    int? ParentId,
    AccountCategory Category,
    EntryDirection NormalBalance,
    bool AllowNegativeBalance);

public class AccountManagementService(TemplateDbContext db) : IScopedDependency
{
    public async Task<IReadOnlyList<Account>> ListAccountsAsync(CancellationToken cancellationToken = default)
    {
        return await db.Accounts
            .Include(a => a.Parent)
            .OrderBy(a => a.Code)
            .ToListAsync(cancellationToken);
    }

    public async Task<Account> CreateAccountAsync(
        CreateSubAccountRequest request,
        CancellationToken cancellationToken = default)
    {
        var code = request.Code.Trim();
        var name = request.Name.Trim();
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(name))
        {
            throw new AccountingInvariantException("AccountFieldsRequired", "Account code and name are required.");
        }

        if (code.Length > 32 || !code.All(c => char.IsLetterOrDigit(c) || c is '.' or '-'))
        {
            throw new AccountingInvariantException("InvalidAccountCode", "Account code may only contain digits, letters, dots, or hyphens.");
        }

        if (await db.Accounts.AnyAsync(a => a.Code == code, cancellationToken))
        {
            throw new AccountingInvariantException("DuplicateAccountCode", $"Account code '{code}' already exists.");
        }

        var category = request.Category;
        var normalBalance = request.NormalBalance;
        if (request.ParentId.HasValue)
        {
            var parent = await db.Accounts.FirstOrDefaultAsync(a => a.Id == request.ParentId.Value, cancellationToken)
                         ?? throw new AccountingInvariantException("ParentAccountNotFound", "Selected parent account was not found.");
            category = parent.Category;
            normalBalance = parent.NormalBalance;
            if (!code.StartsWith(parent.Code, StringComparison.Ordinal))
            {
                throw new AccountingInvariantException("SubAccountCodePrefixMismatch",
                    $"Sub-account code '{code}' must start with its parent account code '{parent.Code}'.");
            }
        }

        var account = new Account
        {
            Code = code,
            Name = name,
            Category = category,
            NormalBalance = normalBalance,
            ParentId = request.ParentId,
            IsEnabled = true,
            IsSystemPreset = false,
            AllowNegativeBalance = request.AllowNegativeBalance
        };
        db.Accounts.Add(account);
        await db.SaveChangesAsync(cancellationToken);
        return account;
    }

    public async Task<Account> SetEnabledAsync(int accountId, bool isEnabled, CancellationToken cancellationToken = default)
    {
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken)
                      ?? throw new AccountingInvariantException("InvalidAccount", "Account not found.");

        if (account.IsSystemPreset && !isEnabled)
        {
            throw new AccountingInvariantException("CannotDisablePresetAccount",
                "System preset statutory accounts cannot be disabled.");
        }

        account.IsEnabled = isEnabled;
        await db.SaveChangesAsync(cancellationToken);
        return account;
    }
}
