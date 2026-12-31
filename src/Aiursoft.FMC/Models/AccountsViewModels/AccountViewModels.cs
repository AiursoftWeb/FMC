using System.ComponentModel.DataAnnotations;
using Aiursoft.FMC.Entities;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.FMC.Models.AccountsViewModels;

public class AccountIndexViewModel : UiStackLayoutViewModel
{
    public AccountIndexViewModel()
    {
        PageTitle = "Chart of Accounts";
    }

    public IReadOnlyList<Account> Accounts { get; init; } = [];
}

public class CreateAccountInput
{
    [Required(ErrorMessage = "The {0} field is required.")]
    [MaxLength(32)]
    public string Code { get; set; } = string.Empty;

    [Required(ErrorMessage = "The {0} field is required.")]
    [MaxLength(128)]
    public string Name { get; set; } = string.Empty;

    public int? ParentId { get; set; }

    public AccountCategory Category { get; set; } = AccountCategory.Expense;

    public EntryDirection NormalBalance { get; set; } = EntryDirection.Debit;

    public bool AllowNegativeBalance { get; set; } = true;
}
