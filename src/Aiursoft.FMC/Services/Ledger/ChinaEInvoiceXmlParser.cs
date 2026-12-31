using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Aiursoft.FMC.Services.Ledger;

public sealed record ParsedChinaEInvoice(
    string? InvoiceNo,
    DateOnly? IssueDate,
    string? SellerName,
    string? BuyerName,
    decimal? AmountWithoutTax,
    decimal? TaxAmount,
    decimal? TotalAmountWithTax,
    string? ItemSummary);

/// <summary>
/// Deterministic, XXE-safe parser for China digital e-invoice (数电票) XML files aligned with
/// the Ministry of Finance Electronic Voucher Accounting Data Standard.
/// </summary>
public static class ChinaEInvoiceXmlParser
{
    private const long MaxXmlChars = 5 * 1024 * 1024;

    public static ParsedChinaEInvoice? TryParseFile(string physicalPath)
    {
        if (!File.Exists(physicalPath))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(physicalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return TryParseStream(stream);
        }
        catch
        {
            return null;
        }
    }

    public static ParsedChinaEInvoice? TryParseStream(Stream stream)
    {
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxXmlChars,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true
            };
            using var reader = XmlReader.Create(stream, settings);
            var doc = XDocument.Load(reader);
            if (doc.Root is null)
            {
                return null;
            }

            var elements = doc.Descendants().ToList();
            string? FindFirst(params string[] localNames)
            {
                foreach (var name in localNames)
                {
                    var found = elements.FirstOrDefault(e =>
                        !e.HasElements &&
                        string.Equals(e.Name.LocalName, name, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(e.Value));
                    if (found is not null)
                    {
                        return found.Value.Trim();
                    }
                }
                return null;
            }

            var invoiceNo = FindFirst("InvoiceNumber", "EIid", "Fphm", "InvoiceNo");
            var rawDate = FindFirst("IssueTime", "Kprq", "IssueDate", "InvoiceDate");
            var sellerName = FindFirst("SellerName", "Xsfmc", "Seller");
            var buyerName = FindFirst("BuyerName", "Gmfmc", "Buyer");
            var rawTotal = FindFirst("TotalTax-includedAmount", "TotalTaxIncludedAmount", "Jshj", "TaxInclusiveTotalAmount");
            var rawNet = FindFirst("TotalAmWithoutTax", "Hjje", "TaxExclusiveTotalAmount", "AmountWithoutTax");
            var rawTax = FindFirst("TotalTaxAm", "Hjse", "TotalTaxAmount", "TaxAmount");
            var itemName = FindFirst("ItemName", "Xmmc", "GoodsName", "ServiceName");

            DateOnly? issueDate = TryParseDate(rawDate);
            decimal? total = TryParseDecimal(rawTotal);
            decimal? net = TryParseDecimal(rawNet);
            decimal? tax = TryParseDecimal(rawTax);

            if (total is null && net.HasValue)
            {
                total = net.Value + (tax ?? 0m);
            }

            if (invoiceNo is null && sellerName is null && total is null && net is null)
            {
                return null;
            }

            return new ParsedChinaEInvoice(
                invoiceNo,
                issueDate,
                sellerName,
                buyerName,
                net,
                tax,
                total,
                itemName);
        }
        catch
        {
            return null;
        }
    }

    private static DateOnly? TryParseDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        var datePart = trimmed.Length >= 10 ? trimmed[..10] : trimmed;
        string[] exactFormats = ["yyyy-MM-dd", "yyyy-M-d", "yyyy/MM/dd", "yyyy/M/d", "yyyy年M月d日", "yyyy年MM月dd日"];
        if (DateOnly.TryParseExact(datePart, exactFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d1) ||
            DateOnly.TryParseExact(trimmed, exactFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out d1))
        {
            return d1;
        }

        // Also handle Chinese date strings with trailing time component, e.g. "2026年1月5日 19:30:00"
        var dayCharIndex = trimmed.IndexOf('日');
        if (dayCharIndex > 0)
        {
            var cnDatePart = trimmed[..(dayCharIndex + 1)];
            if (DateOnly.TryParseExact(cnDatePart, ["yyyy年M月d日", "yyyy年MM月dd日"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var dCn))
            {
                return dCn;
            }
        }

        var digits = new string(trimmed.Where(char.IsDigit).ToArray());
        if (digits.Length >= 8 &&
            DateOnly.TryParseExact(digits[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d2))
        {
            return d2;
        }

        return null;
    }

    private static decimal? TryParseDecimal(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var cleaned = raw.Trim().Replace(",", string.Empty).Replace("¥", string.Empty).Replace("￥", string.Empty);
        return decimal.TryParse(cleaned, NumberStyles.Number, CultureInfo.InvariantCulture, out var val)
            ? decimal.Round(val, 2, MidpointRounding.AwayFromZero)
            : null;
    }
}
