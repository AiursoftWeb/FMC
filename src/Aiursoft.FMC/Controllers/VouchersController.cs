using System.Security.Claims;
using Aiursoft.FMC.Authorization;
using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Models.VouchersViewModels;
using Aiursoft.FMC.Services;
using Aiursoft.FMC.Services.FileStorage;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Aiursoft.FMC.Controllers;

[Authorize]
[LimitPerMin]
public class VouchersController(
    TemplateDbContext db,
    VoucherService voucherService,
    StorageService storageService,
    FileDeliveryPolicy deliveryPolicy,
    ImageProcessingService imageProcessing,
    IAuthorizationService authorizationService,
    FinanceMessageLocalizer messageLocalizer,
    IStringLocalizer<VouchersController> localizer) : Controller
{
    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanViewProjectFinance)]
    [RenderInNavBar(
        NavGroupName = "Finance",
        NavGroupOrder = 1,
        CascadedLinksGroupName = "Ledger & Vouchers",
        CascadedLinksIcon = "book-open",
        CascadedLinksOrder = 2,
        LinkText = "Vouchers & Review Queue",
        LinkOrder = 1)]
    public async Task<IActionResult> Index(
        VoucherStatus? status = null,
        string? period = null,
        int? projectTagId = null,
        CancellationToken cancellationToken = default)
    {
        var canViewPayroll = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanViewConfidentialPayroll)).Succeeded;
        var vouchers = await voucherService.ListVouchersAsync(
            status, period, projectTagId,
            includeConfidentialPayroll: canViewPayroll,
            take: 150,
            cancellationToken: cancellationToken);

        var draftQuery = db.Vouchers.Where(v => v.Status == VoucherStatus.Draft);
        if (!canViewPayroll)
        {
            draftQuery = draftQuery.Where(v =>
                v.SourceType != VoucherSourceType.Payroll &&
                (v.ReversedVoucher == null || v.ReversedVoucher.SourceType != VoucherSourceType.Payroll) &&
                !v.Entries.Any(e => e.Account.Code.StartsWith(StandardAccountCodes.EmployeePayrollPayable)));
        }
        var draftCount = await draftQuery.CountAsync(cancellationToken);
        var locks = await db.AccountingPeriodLocks
            .Include(l => l.ClosedByUser)
            .Include(l => l.ReopenedByUser)
            .OrderByDescending(l => l.Period)
            .Take(24)
            .ToListAsync(cancellationToken);

        var canDraft = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanCreateVoucherDrafts)).Succeeded;
        var canPost = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanPostVouchers)).Succeeded;
        var canReopen = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanReopenClosedPeriod)).Succeeded;

        return this.StackView(new VoucherIndexViewModel
        {
            Vouchers = vouchers,
            SelectedStatus = status,
            SelectedPeriod = period,
            SelectedProjectTagId = projectTagId,
            DraftCount = draftCount,
            PeriodLocks = locks,
            CanCreateVoucherDrafts = canDraft,
            CanPostVouchers = canPost,
            CanReopenClosedPeriod = canReopen
        });
    }

    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanCreateVoucherDrafts)]
    [RenderInNavBar(
        NavGroupName = "Finance",
        NavGroupOrder = 1,
        CascadedLinksGroupName = "Ledger & Vouchers",
        CascadedLinksIcon = "book-open",
        CascadedLinksOrder = 2,
        LinkText = "Quick Voucher Template",
        LinkOrder = 2)]
    public async Task<IActionResult> CreateFromTemplate(
        VoucherTemplateKind? template = null,
        int? projectTagId = null,
        string? counterparty = null,
        string? invoiceNo = null,
        decimal? amount = null,
        CancellationToken cancellationToken = default)
    {
        var model = new CreateFromTemplateViewModel
        {
            Template = template ?? VoucherTemplateKind.PreSalesReimbursement,
            ProjectTagId = projectTagId,
            Counterparty = counterparty,
            InvoiceNo = invoiceNo,
            Amount = amount ?? 0m,
            Projects = await LoadProjectsAsync(cancellationToken),
            ExpenseAccounts = await LoadExpenseAccountsAsync(cancellationToken)
        };
        return this.StackView(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanCreateVoucherDrafts)]
    public async Task<IActionResult> CreateFromTemplate(
        CreateFromTemplateViewModel model,
        CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        if (!ModelState.IsValid)
        {
            model.Projects = await LoadProjectsAsync(cancellationToken);
            model.ExpenseAccounts = await LoadExpenseAccountsAsync(cancellationToken);
            return this.StackView(model);
        }

        try
        {
            var result = await voucherService.CreateFromTemplateAsync(
                new VoucherTemplateRequest(
                    model.Template,
                    model.VoucherDate,
                    model.Amount,
                    model.Summary,
                    model.ProjectTagId,
                    model.Counterparty,
                    model.DueDate,
                    model.InvoiceNo,
                    model.TaxAmount,
                    model.PrepaymentOffsetAmount,
                    model.PaidByEmployeeAdvance,
                    model.ChargeToInventory,
                    model.IsLongTermOverOneYear,
                    model.IsInputVatDeductible,
                    model.ExpenseAccountCode,
                    model.EmployeeReimbursementPayee),
                userId,
                cancellationToken);

            TempData["Success"] = localizer["Draft voucher {0} created. Review details and submit for accountant posting.", result.Voucher.WordNo].Value;
            if (result.Warnings.Count > 0)
            {
                TempData["Warning"] = string.Join(" | ", result.Warnings.Select(messageLocalizer.Localize));
            }

            return RedirectToAction(nameof(Details), new { id = result.Voucher.Id });
        }
        catch (AccountingInvariantException ex)
        {
            ModelState.AddModelError(string.Empty, messageLocalizer.Localize(ex));
            model.Projects = await LoadProjectsAsync(cancellationToken);
            model.ExpenseAccounts = await LoadExpenseAccountsAsync(cancellationToken);
            return this.StackView(model);
        }
    }

    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanCreateVoucherDrafts)]
    public async Task<IActionResult> Create(int? projectTagId = null, CancellationToken cancellationToken = default)
    {
        var canViewPayroll = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanViewConfidentialPayroll)).Succeeded;
        var model = new CreateManualVoucherViewModel
        {
            Entries =
            [
                new() { Direction = EntryDirection.Debit, ProjectTagId = projectTagId },
                new() { Direction = EntryDirection.Credit, ProjectTagId = projectTagId }
            ],
            Accounts = await LoadAllEnabledAccountsAsync(canViewPayroll, cancellationToken),
            Projects = await LoadProjectsAsync(cancellationToken)
        };
        return this.StackView(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanCreateVoucherDrafts)]
    public async Task<IActionResult> Create(
        CreateManualVoucherViewModel model,
        CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        var canViewPayroll = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanViewConfidentialPayroll)).Succeeded;
        var validLines = model.Entries
            .Where(e => e.AccountId > 0 && e.Amount > 0)
            .Select(e => new VoucherEntryDraftInput(
                e.AccountId,
                e.Direction,
                e.Amount,
                e.ProjectTagId,
                e.Counterparty,
                e.DueDate,
                e.InvoiceNo,
                e.Memo))
            .ToList();

        if (!ModelState.IsValid || validLines.Count < 2)
        {
            if (validLines.Count < 2)
            {
                ModelState.AddModelError(string.Empty, localizer["Please enter at least two valid lines with positive amounts."].Value);
            }
            model.Accounts = await LoadAllEnabledAccountsAsync(canViewPayroll, cancellationToken);
            model.Projects = await LoadProjectsAsync(cancellationToken);
            return this.StackView(model);
        }

        if (!canViewPayroll)
        {
            var accountIds = validLines.Select(l => l.AccountId).Distinct().ToArray();
            var touchesPayrollAccount = await db.Accounts.AnyAsync(
                a => accountIds.Contains(a.Id) && a.Code.StartsWith(StandardAccountCodes.EmployeePayrollPayable),
                cancellationToken);
            if (touchesPayrollAccount)
            {
                return Forbid();
            }
        }

        try
        {
            var result = await voucherService.CreateDraftAsync(
                new CreateVoucherDraftRequest(model.VoucherDate, model.Summary, VoucherSourceType.Manual, validLines),
                userId,
                cancellationToken);

            TempData["Success"] = localizer["Manual draft voucher {0} created.", result.Voucher.WordNo].Value;
            if (result.Warnings.Count > 0)
            {
                TempData["Warning"] = string.Join(" | ", result.Warnings.Select(messageLocalizer.Localize));
            }
            return RedirectToAction(nameof(Details), new { id = result.Voucher.Id });
        }
        catch (AccountingInvariantException ex)
        {
            ModelState.AddModelError(string.Empty, messageLocalizer.Localize(ex));
            model.Accounts = await LoadAllEnabledAccountsAsync(canViewPayroll, cancellationToken);
            model.Projects = await LoadProjectsAsync(cancellationToken);
            return this.StackView(model);
        }
    }

    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanCreateVoucherDrafts)]
    public async Task<IActionResult> Edit(int id, CancellationToken cancellationToken = default)
    {
        var voucher = await voucherService.GetVoucherByIdAsync(id, cancellationToken);
        if (voucher is null)
        {
            return NotFound();
        }

        var canViewPayroll = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanViewConfidentialPayroll)).Succeeded;
        if (!canViewPayroll && VoucherService.IsConfidentialPayrollVoucher(voucher))
        {
            return Forbid();
        }

        if (voucher.Status != VoucherStatus.Draft)
        {
            TempData["Error"] = localizer["Posted or reversed vouchers are immutable. Use voucher reversal to correct errors."].Value;
            return RedirectToAction(nameof(Details), new { id });
        }

        if (voucher.SourceType == VoucherSourceType.Depreciation)
        {
            TempData["Error"] = localizer["System-generated depreciation drafts cannot be edited manually. Delete the draft or adjust the asset card instead."].Value;
            return RedirectToAction(nameof(Details), new { id });
        }

        var model = new EditManualVoucherViewModel
        {
            Id = voucher.Id,
            WordNo = voucher.WordNo,
            VoucherDate = voucher.VoucherDate,
            Summary = voucher.Summary,
            Entries = voucher.Entries
                .OrderBy(e => e.LineNo)
                .Select(e => new ManualEntryLineInput
                {
                    AccountId = e.AccountId,
                    Direction = e.Direction,
                    Amount = e.Amount,
                    ProjectTagId = e.ProjectTagId,
                    Counterparty = e.Counterparty,
                    DueDate = e.DueDate,
                    InvoiceNo = e.InvoiceNo,
                    Memo = e.Memo
                })
                .ToList(),
            Accounts = await LoadAllEnabledAccountsAsync(canViewPayroll, cancellationToken),
            Projects = await LoadProjectsAsync(cancellationToken)
        };
        if (model.Entries.Count < 2)
        {
            while (model.Entries.Count < 2)
            {
                model.Entries.Add(new ManualEntryLineInput
                {
                    Direction = model.Entries.Count == 0 ? EntryDirection.Debit : EntryDirection.Credit
                });
            }
        }

        return this.StackView(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanCreateVoucherDrafts)]
    public async Task<IActionResult> Edit(
        int id,
        EditManualVoucherViewModel model,
        CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        model.Id = id;
        if (await IsConfidentialPayrollDeniedAsync(id, cancellationToken))
        {
            return Forbid();
        }

        var canViewPayroll = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanViewConfidentialPayroll)).Succeeded;
        var validLines = model.Entries
            .Where(e => e.AccountId > 0 && e.Amount > 0)
            .Select(e => new VoucherEntryDraftInput(
                e.AccountId,
                e.Direction,
                e.Amount,
                e.ProjectTagId,
                e.Counterparty,
                e.DueDate,
                e.InvoiceNo,
                e.Memo))
            .ToList();

        if (!ModelState.IsValid || validLines.Count < 2)
        {
            if (validLines.Count < 2)
            {
                ModelState.AddModelError(string.Empty, localizer["Please enter at least two valid lines with positive amounts."].Value);
            }
            var existing = await db.Vouchers.Where(v => v.Id == id).Select(v => v.WordNo).FirstOrDefaultAsync(cancellationToken);
            model.WordNo = existing ?? model.WordNo;
            model.Accounts = await LoadAllEnabledAccountsAsync(canViewPayroll, cancellationToken);
            model.Projects = await LoadProjectsAsync(cancellationToken);
            return this.StackView(model);
        }

        if (!canViewPayroll)
        {
            var accountIds = validLines.Select(l => l.AccountId).Distinct().ToArray();
            var touchesPayrollAccount = await db.Accounts.AnyAsync(
                a => accountIds.Contains(a.Id) && a.Code.StartsWith(StandardAccountCodes.EmployeePayrollPayable),
                cancellationToken);
            if (touchesPayrollAccount)
            {
                return Forbid();
            }
        }

        try
        {
            var result = await voucherService.UpdateDraftAsync(
                id,
                new UpdateVoucherDraftRequest(model.VoucherDate, model.Summary, validLines),
                userId,
                cancellationToken);

            TempData["Success"] = localizer["Draft voucher {0} updated.", result.Voucher.WordNo].Value;
            if (result.Warnings.Count > 0)
            {
                TempData["Warning"] = string.Join(" | ", result.Warnings.Select(messageLocalizer.Localize));
            }
            return RedirectToAction(nameof(Details), new { id = result.Voucher.Id });
        }
        catch (AccountingInvariantException ex)
        {
            ModelState.AddModelError(string.Empty, messageLocalizer.Localize(ex));
            model.Accounts = await LoadAllEnabledAccountsAsync(canViewPayroll, cancellationToken);
            model.Projects = await LoadProjectsAsync(cancellationToken);
            return this.StackView(model);
        }
    }

    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanViewProjectFinance)]
    public async Task<IActionResult> Details(int id, CancellationToken cancellationToken = default)
    {
        var voucher = await voucherService.GetVoucherByIdAsync(id, cancellationToken);
        if (voucher is null)
        {
            return NotFound();
        }

        // Invariant 7: Hide confidential payroll vouchers (2211 lines) from users without CanViewConfidentialPayroll
        var canViewPayroll = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanViewConfidentialPayroll)).Succeeded;
        if (!canViewPayroll && VoucherService.IsConfidentialPayrollVoucher(voucher))
        {
            return Forbid();
        }

        var canDraft = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanCreateVoucherDrafts)).Succeeded;
        var canPost = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanPostVouchers)).Succeeded;

        var uploadUrl = canDraft && voucher.Status == VoucherStatus.Draft
            ? storageService.GetUploadUrl(
                VoucherService.GetVoucherVaultSubfolder(voucher.Id),
                isVault: true,
                maxSizeInMb: 20,
                allowedExtensions: "pdf png jpg jpeg webp ofd xml")
            : string.Empty;

        return this.StackView(new VoucherDetailsViewModel
        {
            Voucher = voucher,
            TotalDebit = voucher.Entries.Where(e => e.Direction == EntryDirection.Debit).Sum(e => e.Amount),
            TotalCredit = voucher.Entries.Where(e => e.Direction == EntryDirection.Credit).Sum(e => e.Amount),
            CanEditDraft = canDraft && voucher.Status == VoucherStatus.Draft,
            CanPostVouchers = canPost,
            AttachmentUploadEndpoint = uploadUrl
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanCreateVoucherDrafts)]
    public async Task<IActionResult> AttachEvidence(
        int id,
        string storagePath,
        string fileName,
        AttachmentKind kind = AttachmentKind.Invoice,
        CancellationToken cancellationToken = default)
    {
        if (await IsConfidentialPayrollDeniedAsync(id, cancellationToken))
        {
            return Forbid();
        }

        if (string.IsNullOrWhiteSpace(storagePath))
        {
            TempData["Error"] = localizer["Please upload an attachment file before saving."].Value;
            return RedirectToAction(nameof(Details), new { id });
        }

        try
        {
            var effectiveName = string.IsNullOrWhiteSpace(fileName) ? Path.GetFileName(storagePath) : fileName;
            var (_, warnings) = await voucherService.AttachFileToDraftAsync(id, effectiveName, storagePath, kind, cancellationToken);
            TempData["Success"] = localizer["Attachment linked to draft voucher."].Value;
            if (warnings.Count > 0)
            {
                TempData["Warning"] = string.Join(" | ", warnings.Select(messageLocalizer.Localize));
            }
        }
        catch (AccountingInvariantException ex)
        {
            TempData["Error"] = messageLocalizer.Localize(ex);
        }
        catch (ArgumentException ex)
        {
            TempData["Error"] = ex.Message;
        }

        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanViewProjectFinance)]
    public async Task<IActionResult> Attachment(
        int attachmentId,
        bool download = false,
        CancellationToken cancellationToken = default)
    {
        var attachment = await db.VoucherAttachments
            .Include(a => a.Voucher)
                .ThenInclude(v => v.ReversedVoucher)
            .Include(a => a.Voucher)
                .ThenInclude(v => v.Entries)
                .ThenInclude(e => e.Account)
            .FirstOrDefaultAsync(a => a.Id == attachmentId, cancellationToken);
        if (attachment is null)
        {
            return NotFound();
        }

        var canViewPayroll = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanViewConfidentialPayroll)).Succeeded;
        if (!canViewPayroll && VoucherService.IsConfidentialPayrollVoucher(attachment.Voucher))
        {
            return Forbid();
        }

        string physicalPath;
        try
        {
            physicalPath = storageService.GetFilePhysicalPath(attachment.StoragePath, isVault: true);
        }
        catch (ArgumentException)
        {
            return BadRequest();
        }

        if (!System.IO.File.Exists(physicalPath))
        {
            return NotFound();
        }

        if (download || !deliveryPolicy.CanRenderInline(Request))
        {
            return this.WebFile(physicalPath, isPrivate: true);
        }

        // Verify signature before verified inline preview (PDF or sanitized EXIF-stripped raster image only); everything else downloads as attachment.
        var ext = Path.GetExtension(physicalPath).TrimStart('.').ToLowerInvariant();
        if (ext == "pdf" && await IsValidPdfAsync(physicalPath, cancellationToken))
        {
            return this.VerifiedInlineFile(physicalPath, "application/pdf", isPrivate: true);
        }

        if (ext is "png" or "jpg" or "jpeg" or "webp" && await imageProcessing.IsValidImageAsync(physicalPath))
        {
            var sanitizedPath = await imageProcessing.ClearExifAsync(attachment.StoragePath, isVault: true);
            if (Path.GetFullPath(sanitizedPath).Equals(Path.GetFullPath(physicalPath), StringComparison.Ordinal))
            {
                return this.WebFile(physicalPath, isPrivate: true);
            }
            var mediaType = ext switch
            {
                "png" => "image/png",
                "webp" => "image/webp",
                _ => "image/jpeg"
            };
            return this.VerifiedInlineFile(sanitizedPath, mediaType, isPrivate: true);
        }

        return this.WebFile(physicalPath, isPrivate: true);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanPostVouchers)]
    public async Task<IActionResult> Post(int id, CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        if (await IsConfidentialPayrollDeniedAsync(id, cancellationToken))
        {
            return Forbid();
        }

        try
        {
            var posted = await voucherService.PostVoucherAsync(id, userId, cancellationToken);
            TempData["Success"] = localizer["Voucher {0} posted to the general ledger.", posted.WordNo].Value;
            if (posted.SourceType is VoucherSourceType.Manual or VoucherSourceType.AiDraft && !posted.Attachments.Any())
            {
                TempData["Warning"] = localizer["Compliance reminder: voucher {0} was posted without any attached original invoice, bank slip, or contract.", posted.WordNo].Value;
            }
        }
        catch (AccountingInvariantException ex)
        {
            TempData["Error"] = messageLocalizer.Localize(ex);
        }

        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanPostVouchers)]
    public async Task<IActionResult> Reverse(
        int id,
        DateOnly reversalDate,
        string reason,
        CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        if (await IsConfidentialPayrollDeniedAsync(id, cancellationToken))
        {
            return Forbid();
        }

        try
        {
            var reversal = await voucherService.ReverseVoucherAsync(id, reversalDate, reason, userId, cancellationToken);
            TempData["Success"] = localizer["Created reversing voucher {0}.", reversal.WordNo].Value;
            return RedirectToAction(nameof(Details), new { id = reversal.Id });
        }
        catch (AccountingInvariantException ex)
        {
            TempData["Error"] = messageLocalizer.Localize(ex);
            return RedirectToAction(nameof(Details), new { id });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanCreateVoucherDrafts)]
    public async Task<IActionResult> DeleteDraft(int id, CancellationToken cancellationToken = default)
    {
        if (await IsConfidentialPayrollDeniedAsync(id, cancellationToken))
        {
            return Forbid();
        }

        try
        {
            await voucherService.DeleteDraftAsync(id, cancellationToken);
            TempData["Success"] = localizer["Draft voucher deleted."].Value;
            return RedirectToAction(nameof(Index));
        }
        catch (AccountingInvariantException ex)
        {
            TempData["Error"] = messageLocalizer.Localize(ex);
            return RedirectToAction(nameof(Details), new { id });
        }
    }

    private async Task<bool> IsConfidentialPayrollDeniedAsync(int voucherId, CancellationToken cancellationToken)
    {
        var canViewPayroll = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanViewConfidentialPayroll)).Succeeded;
        if (canViewPayroll)
        {
            return false;
        }

        return await db.Vouchers.AnyAsync(
            v => v.Id == voucherId &&
                 (v.SourceType == VoucherSourceType.Payroll ||
                  (v.ReversedVoucher != null && v.ReversedVoucher.SourceType == VoucherSourceType.Payroll) ||
                  v.Entries.Any(e => e.Account.Code.StartsWith(StandardAccountCodes.EmployeePayrollPayable))),
            cancellationToken);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanPostVouchers)]
    public async Task<IActionResult> TogglePeriodLock(
        string period,
        bool close,
        string? reopenReason = null,
        CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        try
        {
            if (close)
            {
                await voucherService.ClosePeriodAsync(period, userId, cancellationToken);
                TempData["Success"] = localizer["Accounting period {0} is now locked.", period].Value;
            }
            else
            {
                var canReopen = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanReopenClosedPeriod)).Succeeded;
                if (!canReopen)
                {
                    return Forbid();
                }

                await voucherService.ReopenPeriodAsync(period, reopenReason ?? string.Empty, userId, cancellationToken);
                TempData["Success"] = localizer["Accounting period {0} has been reopened.", period].Value;
            }
        }
        catch (AccountingInvariantException ex)
        {
            TempData["Error"] = messageLocalizer.Localize(ex);
        }

        return RedirectToAction(nameof(Index), new { period });
    }

    private static async Task<bool> IsValidPdfAsync(string path, CancellationToken cancellationToken)
    {
        var header = new byte[5];
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var read = await stream.ReadAsync(header.AsMemory(0, 5), cancellationToken);
        return read == 5 &&
               header[0] == (byte)'%' &&
               header[1] == (byte)'P' &&
               header[2] == (byte)'D' &&
               header[3] == (byte)'F' &&
               header[4] == (byte)'-';
    }

    private async Task<IReadOnlyList<SelectProjectOption>> LoadProjectsAsync(CancellationToken cancellationToken) =>
        await db.ProjectTags
            .Where(p => !p.IsArchived)
            .OrderBy(p => p.Code)
            .Select(p => new SelectProjectOption(p.Id, p.Code, p.Name))
            .ToListAsync(cancellationToken);

    private async Task<IReadOnlyList<SelectAccountOption>> LoadAllEnabledAccountsAsync(
        bool includeConfidentialPayroll,
        CancellationToken cancellationToken)
    {
        var query = db.Accounts.Where(a => a.IsEnabled);
        if (!includeConfidentialPayroll)
        {
            query = query.Where(a => !a.Code.StartsWith(StandardAccountCodes.EmployeePayrollPayable));
        }

        return await query
            .OrderBy(a => a.Code)
            .Select(a => new SelectAccountOption(a.Id, a.Code, a.Name))
            .ToListAsync(cancellationToken);
    }

    private async Task<IReadOnlyList<SelectAccountOption>> LoadExpenseAccountsAsync(CancellationToken cancellationToken) =>
        await db.Accounts
            .Where(a => a.IsEnabled && (a.Category == AccountCategory.Expense || a.Category == AccountCategory.Cost))
            .OrderBy(a => a.Code)
            .Select(a => new SelectAccountOption(a.Id, a.Code, a.Name))
            .ToListAsync(cancellationToken);
}
