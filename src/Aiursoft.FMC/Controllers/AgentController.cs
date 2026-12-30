using System.Globalization;
using System.Security.Claims;
using Aiursoft.AgentKit;
using Aiursoft.FMC.Authorization;
using Aiursoft.FMC.Configuration;
using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Models.AgentViewModels;
using Aiursoft.FMC.Services;
using Aiursoft.FMC.Services.Agents;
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
    IAuthorizationService authorizationService,
    IStringLocalizer<AgentController> localizer) : Controller
{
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

    public sealed record SendMessageRequest(
        string Message,
        Guid? ConversationId = null,
        int? CurrentProjectTagId = null);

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

        var admission = conversations.Send(userContext, input.Message, input.ConversationId, CultureInfo.CurrentUICulture.Name);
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
            messages = snapshot.Messages.Select(m => new
            {
                role = m.Role,
                content = m.Role == "assistant" && string.IsNullOrWhiteSpace(m.Content)
                    ? localizer["Completed."].Value
                    : m.Content,
                toolTraces = m.ToolTraces?.Select(t => new
                {
                    toolName = t.ToolName,
                    status = t.Status,
                    argumentsSummary = t.ArgumentsSummary,
                    error = t.Error
                }).ToArray()
            }).ToArray(),
            activeTools = snapshot.ActiveTools.Select(t => new
            {
                toolName = t.ToolName,
                status = t.Status,
                argumentsSummary = t.ArgumentsSummary,
                error = t.Error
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
