using System.Globalization;
using System.Security.Claims;
using System.Text;
using Aiursoft.AgentKit;
using Aiursoft.FMC.Authorization;
using Aiursoft.FMC.Configuration;
using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Models.AgentViewModels;
using Aiursoft.FMC.Services;
using Aiursoft.FMC.Services.Agents;
using Aiursoft.FMC.Services.FileStorage;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace Aiursoft.FMC.Controllers;

[Authorize(Policy = AppPermissionNames.CanUseFinanceAgent)]
public class AgentController(
    TemplateDbContext db,
    GlobalSettingsService settings,
    FinanceConversationService conversations,
    StorageService storageService,
    IAuthorizationService authorizationService,
    IStringLocalizer<AgentController> localizer) : Controller
{
    private const long MaxAgentAttachmentBytes = 10 * 1024 * 1024;
    private static readonly HashSet<string> AllowedAttachmentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".png", ".jpg", ".jpeg", ".webp", ".ofd", ".xml"
    };
    private static readonly JsonSerializerSettings CamelJsonSettings = new()
    {
        ContractResolver = new CamelCasePropertyNamesContractResolver()
    };

    public static bool IsAgentConfigured(string? endpoint, string? model) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" &&
        !string.IsNullOrWhiteSpace(model);

    [HttpGet]
    [LimitPerMin(60)]
    [RenderInNavBar(
        NavGroupName = "Finance",
        NavGroupOrder = 1,
        CascadedLinksGroupName = "AI Assistant",
        CascadedLinksIcon = "sparkles",
        CascadedLinksOrder = 3,
        LinkText = "Finance AI Assistant",
        LinkOrder = 1)]
    public async Task<IActionResult> Index()
    {
        var configured = await IsConfiguredAsync();
        return this.StackView(new AgentIndexViewModel { Configured = configured });
    }

    public sealed record StagedAttachmentInput(string StoragePath, string FileName, string? Kind = null);

    public sealed record SendMessageRequest(
        string Message,
        Guid? ConversationId = null,
        int? CurrentProjectTagId = null,
        IReadOnlyList<StagedAttachmentInput>? Attachments = null);

    [HttpPost]
    [ValidateAntiForgeryToken]
    [LimitPerMin]
    [RequestSizeLimit(MaxAgentAttachmentBytes + 128 * 1024)]
    public async Task<IActionResult> UploadAttachment(IFormFile? file, CancellationToken cancellationToken)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        if (file is null || file.Length <= 0 || file.Length > MaxAgentAttachmentBytes)
        {
            return BadRequest(new { errorMessage = localizer["Please upload a file up to 10 MB."].Value });
        }

        var rawName = Path.GetFileName(file.FileName.Replace('\\', '/')).Trim();
        var ext = Path.GetExtension(rawName);
        if (string.IsNullOrWhiteSpace(rawName) || !AllowedAttachmentExtensions.Contains(ext))
        {
            return BadRequest(new { errorMessage = localizer["Supported attachment formats: PDF, OFD, XML (China e-invoice), PNG, JPG, WEBP."].Value });
        }

        var safeFileName = $"{Guid.NewGuid():N}_{rawName.Replace(' ', '_')}";
        var logicalPath = $"{VoucherService.GetAgentStagingVaultSubfolder(userId)}/{safeFileName}";
        var storedPath = await storageService.Save(logicalPath, file, isVault: true, cancellationToken);

        ParsedChinaEInvoice? parsedInvoice = null;
        if (string.Equals(ext, ".xml", StringComparison.OrdinalIgnoreCase))
        {
            var physicalPath = storageService.GetFilePhysicalPath(storedPath, isVault: true);
            parsedInvoice = ChinaEInvoiceXmlParser.TryParseFile(physicalPath);
        }

        return Json(new
        {
            storagePath = storedPath,
            fileName = rawName,
            kind = "Invoice",
            parsedInvoice = parsedInvoice is null
                ? null
                : new
                {
                    invoiceNo = parsedInvoice.InvoiceNo,
                    issueDate = parsedInvoice.IssueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    sellerName = parsedInvoice.SellerName,
                    buyerName = parsedInvoice.BuyerName,
                    amountWithoutTax = parsedInvoice.AmountWithoutTax,
                    taxAmount = parsedInvoice.TaxAmount,
                    totalAmountWithTax = parsedInvoice.TotalAmountWithTax,
                    itemSummary = parsedInvoice.ItemSummary
                }
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [LimitPerMin(60)]
    public async Task<IActionResult> SendMessage([FromBody] SendMessageRequest? input)
    {
        if (input is null || string.IsNullOrWhiteSpace(input.Message) || input.Message.Length > 2000)
        {
            return BadRequest(new { errorMessage = localizer["Please enter a message of at most 2000 characters."].Value });
        }

        if (!await IsConfiguredAsync())
        {
            return BadRequest(new { errorMessage = localizer["The finance AI assistant is not configured. Configure Endpoint and Model in Global Settings."].Value });
        }

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        var canViewProjectFinance = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanViewProjectFinance)).Succeeded;
        int? verifiedProjectTagId = null;
        if (canViewProjectFinance && input.CurrentProjectTagId.HasValue)
        {
            var exists = await db.ProjectTags.AnyAsync(p => p.Id == input.CurrentProjectTagId.Value);
            if (exists)
            {
                verifiedProjectTagId = input.CurrentProjectTagId.Value;
            }
        }

        var userContext = new FinanceAgentUserContext(
            UserId: userId,
            CanViewProjectFinance: canViewProjectFinance,
            CanManageProjects: (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanManageProjects)).Succeeded,
            CanCreateVoucherDrafts: (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanCreateVoucherDrafts)).Succeeded,
            CanManageAssets: (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanManageAssets)).Succeeded,
            CurrentProjectTagId: verifiedProjectTagId,
            CanViewExecutiveDashboard: (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanViewExecutiveDashboard)).Succeeded);

        // Validate any staged chat attachments belong strictly to this user's Vault folder and append structured metadata for the model
        string? modelInputOverride = null;
        var displayMessage = input.Message.Trim();
        if (input.Attachments is { Count: > 0 })
        {
            var expectedFolder = VoucherService.GetAgentStagingVaultSubfolder(userId);
            var promptBuilder = new StringBuilder(displayMessage);
            var verifiedNames = new List<string>();
            promptBuilder.AppendLine();
            promptBuilder.AppendLine();
            promptBuilder.AppendLine("[Uploaded attachments available to attach via create_voucher_draft or update_voucher_draft:]");

            foreach (var att in input.Attachments.Take(3))
            {
                if (string.IsNullOrWhiteSpace(att.StoragePath)) continue;
                try
                {
                    var physical = storageService.GetVaultSubfolderFilePhysicalPath(att.StoragePath, expectedFolder);
                    if (!System.IO.File.Exists(physical)) continue;
                    var safeName = Path.GetFileName(string.IsNullOrWhiteSpace(att.FileName) ? att.StoragePath : att.FileName);
                    verifiedNames.Add(safeName);
                    promptBuilder.AppendLine(CultureInfo.InvariantCulture,
                        $"- fileName=\"{safeName}\", attachmentStoragePath=\"{att.StoragePath}\", attachmentKind=\"{att.Kind ?? "Invoice"}\"");

                    if (safeName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                    {
                        var parsed = ChinaEInvoiceXmlParser.TryParseFile(physical);
                        if (parsed is not null)
                        {
                            promptBuilder.AppendLine(CultureInfo.InvariantCulture,
                                $"  Parsed China e-Invoice XML: invoiceNo={parsed.InvoiceNo}, issueDate={parsed.IssueDate:yyyy-MM-dd}, sellerName={parsed.SellerName}, buyerName={parsed.BuyerName}, amountWithoutTax={parsed.AmountWithoutTax:0.00}, taxAmount={parsed.TaxAmount:0.00}, totalWithTax={parsed.TotalAmountWithTax:0.00}, item={parsed.ItemSummary}");
                        }
                    }
                }
                catch (ArgumentException)
                {
                    // Ignore untrusted or out-of-scope paths.
                }
            }

            if (verifiedNames.Count > 0)
            {
                modelInputOverride = promptBuilder.ToString();
                displayMessage = $"{displayMessage}\n📎 {string.Join(", ", verifiedNames)}";
            }
        }

        var admission = conversations.Send(userContext, displayMessage, input.ConversationId, CultureInfo.CurrentUICulture.Name, modelInputOverride);
        if (admission.Error == "NotFound")
        {
            return NotFound();
        }

        if (admission.Error is not null)
        {
            var msg = admission.Error switch
            {
                "Busy" => localizer["A response is already in progress for this conversation."].Value,
                "AwaitingApproval" => localizer["Please approve or reject the pending database action before sending a new message."].Value,
                _ => localizer["The request could not be started."].Value
            };
            return StatusCode(admission.Error == "Busy" ? 429 : 400, new { errorMessage = msg });
        }

        return Json(new { conversationId = admission.ConversationId });
    }

    public sealed record ApprovalDecisionRequest(Guid ConversationId, string CallId);

    [HttpPost]
    [ValidateAntiForgeryToken]
    [LimitPerMin(60)]
    public Task<IActionResult> Approve([FromBody] ApprovalDecisionRequest? input) =>
        ResolveToolApprovalAsync(input, ApprovalDecision.Execute);

    [HttpPost]
    [ValidateAntiForgeryToken]
    [LimitPerMin(60)]
    public Task<IActionResult> Reject([FromBody] ApprovalDecisionRequest? input) =>
        ResolveToolApprovalAsync(input, ApprovalDecision.Reject);

    private async Task<IActionResult> ResolveToolApprovalAsync(ApprovalDecisionRequest? input, ApprovalDecision decision)
    {
        if (input is null || input.ConversationId == Guid.Empty || string.IsNullOrWhiteSpace(input.CallId))
        {
            return BadRequest(new { errorMessage = localizer["Invalid approval request."].Value });
        }

        if (!await IsConfiguredAsync())
        {
            return BadRequest(new { errorMessage = localizer["The finance AI assistant is not configured. Configure Endpoint and Model in Global Settings."].Value });
        }

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        // Re-evaluate live RBAC policies instead of trusting stale permissions captured at SendMessage time
        var freshUserContext = new FinanceAgentUserContext(
            UserId: userId,
            CanViewProjectFinance: (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanViewProjectFinance)).Succeeded,
            CanManageProjects: (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanManageProjects)).Succeeded,
            CanCreateVoucherDrafts: (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanCreateVoucherDrafts)).Succeeded,
            CanManageAssets: (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanManageAssets)).Succeeded,
            CurrentProjectTagId: null,
            CanViewExecutiveDashboard: (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanViewExecutiveDashboard)).Succeeded);

        var admission = conversations.ResolveApproval(freshUserContext, input.ConversationId, input.CallId, decision);
        if (admission.Error == "NotFound")
        {
            return NotFound();
        }

        if (admission.Error == "Forbidden")
        {
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                errorMessage = localizer["Your current permissions no longer allow executing this write tool."].Value
            });
        }

        if (admission.Error is not null)
        {
            var msg = admission.Error switch
            {
                "Busy" => localizer["A response is already in progress for this conversation."].Value,
                "NoPendingApproval" => localizer["This approval request has already been resolved or expired."].Value,
                _ => localizer["Could not apply the approval decision."].Value
            };
            return StatusCode(admission.Error == "Busy" ? 429 : 400, new { errorMessage = msg });
        }

        return Json(new { conversationId = admission.ConversationId });
    }

    [HttpGet]
    [LimitPerMin(240)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult Status(Guid conversationId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        var snapshot = conversations.GetStatus(userId, conversationId);
        if (snapshot is null)
        {
            return NotFound();
        }

        return Json(ToClientSnapshot(snapshot));
    }

    [HttpGet]
    [LimitPerMin(120)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task Stream(Guid conversationId, CancellationToken cancellationToken)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var subscription = conversations.Subscribe(userId, conversationId);
        if (subscription is null)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        using var lease = subscription.Lease;
        Response.Headers.ContentType = "text/event-stream; charset=utf-8";
        Response.Headers.CacheControl = "no-cache, no-transform";
        Response.Headers["X-Accel-Buffering"] = "no";

        await WriteSseEventAsync("snapshot", ToClientSnapshot(subscription.InitialSnapshot), cancellationToken);
        if (subscription.InitialSnapshot.State is not ("Running" or "Cancelling"))
        {
            return;
        }

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                bool hasNext;
                try
                {
                    hasNext = await WaitToReadWithKeepaliveAsync(subscription.Reader, cancellationToken);
                }
                catch (TimeoutException)
                {
                    await Response.WriteAsync(": keepalive\n\n", cancellationToken);
                    await Response.Body.FlushAsync(cancellationToken);
                    continue;
                }

                if (!hasNext)
                {
                    var finalSnapshot = conversations.GetStatus(userId, conversationId);
                    if (finalSnapshot is not null)
                    {
                        await WriteSseEventAsync("snapshot", ToClientSnapshot(finalSnapshot), cancellationToken);
                    }
                    break;
                }

                while (subscription.Reader.TryRead(out var ev))
                {
                    if (ev.Kind == "delta")
                    {
                        await WriteSseEventAsync("delta", new { text = ev.Text ?? string.Empty, reset = ev.Reset }, cancellationToken);
                    }
                    else
                    {
                        var snap = conversations.GetStatus(userId, conversationId);
                        if (snap is null) return;
                        await WriteSseEventAsync("snapshot", ToClientSnapshot(snap), cancellationToken);
                        if (snap.State is not ("Running" or "Cancelling"))
                        {
                            return;
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Client disconnected.
        }
    }

    [HttpGet]
    [LimitPerMin(60)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult Conversations()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        return Json(new
        {
            conversations = conversations.List(userId).Select(c => new
            {
                conversationId = c.ConversationId,
                title = c.Title,
                state = c.State,
                updatedAt = c.UpdatedAt,
                turnCount = c.TurnCount,
                active = c.Active
            }).ToArray()
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [LimitPerMin(60)]
    public IActionResult Cancel(Guid conversationId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        return conversations.Cancel(userId, conversationId) ? Ok() : NotFound();
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [LimitPerMin(60)]
    public IActionResult Delete(Guid conversationId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        return conversations.Delete(userId, conversationId) ? Ok() : NotFound();
    }

    private object ToClientSnapshot(FinanceConversationSnapshot snapshot)
    {
        var localizedError = snapshot.ErrorMessage switch
        {
            "MaxIterations" => localizer["The assistant reached its step limit before finishing. Send a follow-up message to continue."].Value,
            null => null,
            _ => localizer["The assistant could not complete this turn. Please try again."].Value
        };

        return new
        {
            conversationId = snapshot.ConversationId,
            state = snapshot.State,
            version = snapshot.Version,
            streamingText = snapshot.StreamingText,
            pendingApprovalNotice = snapshot.PendingApprovalNotice,
            messages = snapshot.Messages.Select(m => new
            {
                role = m.Role,
                content = m.Role == "assistant" && string.Equals(m.Content, FinanceConversationService.RejectedActionMarker, StringComparison.Ordinal)
                    ? localizer["Action rejected. The operation was cancelled without modifying the database."].Value
                    : (m.Role == "assistant" && string.IsNullOrWhiteSpace(m.Content)
                        ? localizer["Completed."].Value
                        : m.Content),
                toolTraces = m.ToolTraces?.Select(t => new
                {
                    toolName = t.ToolName,
                    status = t.Status,
                    argumentsSummary = t.ArgumentsSummary,
                    error = t.Error,
                    noteText = t.NoteText
                }).ToArray()
            }).ToArray(),
            activeTools = snapshot.ActiveTools.Select(t => new
            {
                toolName = t.ToolName,
                status = t.Status,
                argumentsSummary = t.ArgumentsSummary,
                error = t.Error,
                noteText = t.NoteText
            }).ToArray(),
            pendingApprovals = snapshot.PendingApprovals.Select(p => new
            {
                callId = p.CallId,
                toolName = p.ToolName,
                arguments = p.Arguments
            }).ToArray(),
            errorMessage = localizedError
        };
    }

    private static async Task<bool> WaitToReadWithKeepaliveAsync(
        System.Threading.Channels.ChannelReader<FinanceStreamEvent> reader,
        CancellationToken requestAborted)
    {
        using var keepaliveCts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        keepaliveCts.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            return await reader.WaitToReadAsync(keepaliveCts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new TimeoutException();
        }
    }

    private async Task WriteSseEventAsync(string eventName, object payload, CancellationToken cancellationToken)
    {
        var json = JsonConvert.SerializeObject(payload, CamelJsonSettings);
        await Response.WriteAsync($"event: {eventName}\ndata: {json}\n\n", cancellationToken);
        await Response.Body.FlushAsync(cancellationToken);
    }

    private async Task<bool> IsConfiguredAsync()
    {
        var endpoint = await settings.GetSettingValueAsync(SettingsMap.OpenAiAgentInstance);
        var model = await settings.GetSettingValueAsync(SettingsMap.OpenAiAgentModel);
        return IsAgentConfigured(endpoint, model);
    }
}
