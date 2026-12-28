using System.Globalization;
using System.Security.Claims;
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

namespace Aiursoft.FMC.Controllers;

[Authorize(Policy = AppPermissionNames.CanUseFinanceAgent)]
public class AgentController(
    TemplateDbContext db,
    GlobalSettingsService settings,
    FinanceConversationService conversations,
    IAuthorizationService authorizationService,
    IStringLocalizer<AgentController> localizer) : Controller
{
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
    public async Task<IActionResult> SendMessage([FromBody] SendMessageRequest input)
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
        string? verifiedProjectTitle = null;
        if (canViewProjectFinance && input.CurrentProjectTagId.HasValue)
        {
            var project = await db.ProjectTags
                .Where(p => p.Id == input.CurrentProjectTagId.Value)
                .Select(p => new { p.Id, p.Code, p.Name })
                .FirstOrDefaultAsync();
            if (project is not null)
            {
                verifiedProjectTagId = project.Id;
                verifiedProjectTitle = $"{project.Code} — {project.Name}";
            }
        }

        var userContext = new FinanceAgentUserContext(
            UserId: userId,
            CanViewProjectFinance: canViewProjectFinance,
            CanManageProjects: (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanManageProjects)).Succeeded,
            CanCreateVoucherDrafts: (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanCreateVoucherDrafts)).Succeeded,
            CanManageAssets: (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanManageAssets)).Succeeded,
            CurrentProjectTagId: verifiedProjectTagId,
            CurrentProjectTitle: verifiedProjectTitle);

        var admission = conversations.Send(userContext, input.Message, input.ConversationId, CultureInfo.CurrentUICulture.Name);
        if (admission.Error == "NotFound")
        {
            return NotFound();
        }

        if (admission.Error is not null)
        {
            var msg = admission.Error == "Busy"
                ? localizer["A response is already in progress for this conversation."].Value
                : localizer["The request could not be started."].Value;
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

        var localizedError = snapshot.ErrorMessage switch
        {
            "MaxIterations" => localizer["The assistant reached its step limit before finishing. Send a follow-up message to continue."].Value,
            null => null,
            _ => localizer["The assistant could not complete this turn. Please try again."].Value
        };

        return Json(new
        {
            conversationId = snapshot.ConversationId,
            state = snapshot.State,
            messages = snapshot.Messages.Select(m => new
            {
                role = m.Role,
                content = m.Content,
                toolTraces = m.ToolTraces?.Select(t => new
                {
                    toolName = t.ToolName,
                    status = t.Status,
                    error = t.Error
                }).ToArray()
            }).ToArray(),
            activeTools = snapshot.ActiveTools.Select(t => new
            {
                toolName = t.ToolName,
                status = t.Status,
                error = t.Error
            }).ToArray(),
            errorMessage = localizedError
        });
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
                turnCount = c.TurnCount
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

    private async Task<bool> IsConfiguredAsync()
    {
        var endpoint = await settings.GetSettingValueAsync(SettingsMap.OpenAiAgentInstance);
        var model = await settings.GetSettingValueAsync(SettingsMap.OpenAiAgentModel);
        return IsAgentConfigured(endpoint, model);
    }
}
