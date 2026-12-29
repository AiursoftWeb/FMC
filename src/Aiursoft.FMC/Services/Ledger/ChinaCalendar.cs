using System.Globalization;

namespace Aiursoft.FMC.Services.Ledger;

/// <summary>
/// China Standard Time (UTC+8, Asia/Shanghai) calendar helper for statutory Chinese accounting dates and periods.
/// Timestamps stored in the database remain UTC; business dates (VoucherDate, DueDate, AccountingPeriod) follow CST.
/// </summary>
public static class ChinaCalendar
{
    private static readonly TimeSpan ChinaOffset = TimeSpan.FromHours(8);

    public static DateTime NowChina() => DateTime.UtcNow + ChinaOffset;

    public static DateOnly Today() => DateOnly.FromDateTime(NowChina());

    public static string CurrentPeriod() => Today().ToString("yyyy-MM", CultureInfo.InvariantCulture);
}
