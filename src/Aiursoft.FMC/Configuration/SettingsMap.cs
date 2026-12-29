using Aiursoft.FMC.Models;

namespace Aiursoft.FMC.Configuration;

public class SettingsMap
{
    public const string ProjectName = "ProjectName";
    public const string BrandName = "BrandName";
    public const string BrandHomeUrl = "BrandHomeUrl";
    public const string ProjectLogo = "ProjectLogo";
    public const string AllowUserAdjustNickname = "Allow_User_Adjust_Nickname";
    public const string Icp = "Icp";
    public const string ProcurementVarianceAlertPercent = "ProcurementVarianceAlertPercent";
    public const string TaxpayerStatus = "TaxpayerStatus";
    public const string EnforceMakerCheckerSeparation = "EnforceMakerCheckerSeparation";
    public const string OpenAiAgentInstance = "OpenAiAgentInstance";
    public const string OpenAiAgentModel = "OpenAiAgentModel";
    public const string OpenAiAgentApiToken = "OpenAiAgentApiToken";
    public const string OpenAiAgentCustomInstruction = "OpenAiAgentCustomInstruction";

    public class FakeLocalizer
    {
        public string this[string name] => name;
    }

    private static readonly FakeLocalizer Localizer = new();

    public static readonly List<GlobalSettingDefinition> Definitions = new()
    {
        new GlobalSettingDefinition
        {
            Key = ProjectName,
            Name = Localizer["Project Name"],
            Description = Localizer["The name of the project displayed in the frontend."],
            Type = SettingType.Text,
            DefaultValue = "Aiursoft FMC"
        },
        new GlobalSettingDefinition
        {
            Key = BrandName,
            Name = Localizer["Brand Name"],
            Description = Localizer["The brand name displayed in the footer."],
            Type = SettingType.Text,
            DefaultValue = "Aiursoft"
        },
        new GlobalSettingDefinition
        {
            Key = BrandHomeUrl,
            Name = Localizer["Brand Home URL"],
            Description = Localizer[" The link to the brand's home page."],
            Type = SettingType.Text,
            DefaultValue = "https://www.aiursoft.com/"
        },
        new GlobalSettingDefinition
        {
            Key = ProjectLogo,
            Name = Localizer["Project Logo"],
            Description = Localizer["The logo of the project displayed in the navbar and footer. Support jpg, png, svg."],
            Type = SettingType.File,
            DefaultValue = "",
            Subfolder = "project-logo",
            AllowedExtensions = "jpg png svg",
            MaxSizeInMb = 5
        },
        new GlobalSettingDefinition
        {
            Key = AllowUserAdjustNickname,
            Name = Localizer["Allow User Adjust Nickname"],
            Description = Localizer["Allow users to adjust their nickname in the profile management page."],
            Type = SettingType.Bool,
            DefaultValue = "True"
        },
        new GlobalSettingDefinition
        {
            Key = Icp,
            Name = Localizer["ICP Number"],
            Description = Localizer["The ICP license number for China mainland users. Leave empty to hide."],
            Type = SettingType.Text,
            DefaultValue = ""
        },
        new GlobalSettingDefinition
        {
            Key = ProcurementVarianceAlertPercent,
            Name = Localizer["Procurement Variance Alert Threshold (%)"],
            Description = Localizer["Percentage threshold above budgeted forecast or unit price that triggers a project procurement anomaly alert (default: 5%)."],
            Type = SettingType.Number,
            DefaultValue = "5"
        },
        new GlobalSettingDefinition
        {
            Key = TaxpayerStatus,
            Name = Localizer["Taxpayer Status"],
            Description = Localizer["Entity VAT taxpayer classification under China's Accounting Standards for Small Enterprises."],
            Type = SettingType.Choice,
            DefaultValue = "SmallScale",
            ChoiceOptions = new Dictionary<string, string>
            {
                { "SmallScale", Localizer["Small-Scale Taxpayer"] },
                { "General", Localizer["General Taxpayer"] }
            }
        },
        new GlobalSettingDefinition
        {
            Key = EnforceMakerCheckerSeparation,
            Name = Localizer["Enforce Maker-Checker Separation"],
            Description = Localizer["When enabled, the accountant posting a voucher must be a different user from the draft creator."],
            Type = SettingType.Bool,
            DefaultValue = "False"
        },
        new GlobalSettingDefinition
        {
            Key = OpenAiAgentInstance,
            Name = Localizer["Finance AI Agent Endpoint"],
            Description = Localizer["Full OpenAI-compatible chat completions URL including /v1/chat/completions (e.g. https://api.openai.com/v1/chat/completions or http://localhost:11434/v1/chat/completions). If you enter a URL ending with /v1, /chat/completions is appended automatically."],
            Type = SettingType.Text,
            DefaultValue = "",
            Placeholder = "https://api.openai.com/v1/chat/completions"
        },
        new GlobalSettingDefinition
        {
            Key = OpenAiAgentModel,
            Name = Localizer["Finance AI Agent Model"],
            Description = Localizer["Model identifier available at the configured AI Agent Endpoint (e.g. gpt-4o-mini, deepseek-chat, or qwen2.5:14b)."],
            Type = SettingType.Text,
            DefaultValue = "",
            Placeholder = "gpt-4o-mini"
        },
        new GlobalSettingDefinition
        {
            Key = OpenAiAgentApiToken,
            Name = Localizer["Finance AI Agent API Token"],
            Description = Localizer["Bearer API key for the AI Agent Endpoint. Stored encrypted; leave empty if the endpoint does not require authentication."],
            Type = SettingType.Secret,
            DefaultValue = ""
        },
        new GlobalSettingDefinition
        {
            Key = OpenAiAgentCustomInstruction,
            Name = Localizer["Finance AI Custom Instruction"],
            Description = Localizer["Optional supplemental style or policy guidance appended to the FMC AI assistant system prompt (cannot override Draft-Only or RBAC guardrails)."],
            Type = SettingType.Text,
            DefaultValue = "",
            Placeholder = Localizer["Prefer concise Chinese summaries with CNY amounts."]
        }
    };
}
