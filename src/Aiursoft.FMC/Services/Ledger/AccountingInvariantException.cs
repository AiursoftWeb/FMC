namespace Aiursoft.FMC.Services.Ledger;

public sealed class AccountingInvariantException(string code, string message) : InvalidOperationException(message)
{
    public string Code { get; } = code;
}
