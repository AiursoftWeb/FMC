using Aiursoft.AgentKit;
using Aiursoft.AgentKit.AgentRunner;
using Aiursoft.CSTools.Tools;
using Aiursoft.Canon.TaskQueue;
using Aiursoft.Canon.BackgroundJobs;
using Aiursoft.Canon.ScheduledTasks;
using Aiursoft.DbTools.Switchable;
using Aiursoft.Scanner;
using Aiursoft.FMC.Configuration;
using Aiursoft.WebTools.Abstractions.Models;
using Aiursoft.FMC.InMemory;
using Aiursoft.FMC.MySql;
using Aiursoft.FMC.Services.Agents;
using Aiursoft.FMC.Services.Authentication;
using Aiursoft.FMC.Services.BackgroundJobs;
using Aiursoft.FMC.Sqlite;
using Aiursoft.UiStack.Layout;
using Aiursoft.UiStack.Navigation;
using Microsoft.AspNetCore.Mvc.Razor;
using Aiursoft.ClickhouseLoggerProvider;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using System.Diagnostics.CodeAnalysis;

namespace Aiursoft.FMC;

[ExcludeFromCodeCoverage]
public class Startup : IWebStartup
{
    public void ConfigureServices(IConfiguration configuration, IWebHostEnvironment environment, IServiceCollection services)
    {
        // AppSettings.
        services.Configure<AppSettings>(configuration.GetSection("AppSettings"));

        // Relational database
        var (connectionString, dbType, allowCache) = configuration.GetDbSettings();
        services.AddSwitchableRelationalDatabase(
            dbType: EntryExtends.IsInUnitTests() ? "InMemory" : dbType,
            connectionString: connectionString,
            supportedDbs:
            [
                new MySqlSupportedDb(allowCache: allowCache, splitQuery: false),
                new SqliteSupportedDb(allowCache: allowCache, splitQuery: true),
                new InMemorySupportedDb()
            ]);

        services.AddLogging(builder =>
        {
            builder.AddClickhouse(options => configuration.GetSection("Logging:Clickhouse").Bind(options));
        });

        // Authentication and Authorization
        services.AddTemplateAuth(configuration);

        // Services
        services.AddMemoryCache();
        services.AddHttpClient();
        services.AddHttpClient(OpenAiCompatibleAgentModelClient.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(90));
        services.AddAssemblyDependencies(typeof(Startup).Assembly);
        services.AddSingleton<NavigationState<Startup>>();

        // Unified AgentKit runtime (Draft-Only Finance AI Assistant with checkpointed write approvals)
        services.AddScoped<OpenAiCompatibleAgentModelClient>();
        services.AddScoped<IAgentModelClient>(sp => sp.GetRequiredService<OpenAiCompatibleAgentModelClient>());
        services.AddScoped<IResumableAgentRunner>(sp => AgentRunnerFactory.CreateBounded(sp.GetRequiredService<IAgentModelClient>()));
        services.AddScoped<IAgentRunner>(sp => sp.GetRequiredService<IResumableAgentRunner>());
        services.AddScoped<IFinanceAgentToolCatalog, FinanceAgentToolCatalog>();
        services.AddScoped<IFinanceAgentTurnExecutor, FinanceAgentTurnExecutor>();
        services.AddSingleton<FinanceConversationService>();

        // Background job infrastructure
        services.AddTaskQueueEngine();
        services.AddScheduledTaskEngine();

        // Background jobs
        services.RegisterBackgroundJob<DummyJob>();
        var orphanAvatarCleanupJob = services.RegisterBackgroundJob<OrphanAvatarCleanupJob>();
        var monthlyDepreciationJob = services.RegisterBackgroundJob<MonthlyDepreciationJob>();

        // Scheduled tasks (attach a schedule to any registered background job)
        services.RegisterScheduledTask(
            registration: orphanAvatarCleanupJob,
            period:     TimeSpan.FromHours(6),
            startDelay: TimeSpan.FromMinutes(5));
        services.RegisterScheduledTask(
            registration: monthlyDepreciationJob,
            period:     TimeSpan.FromHours(24),
            startDelay: TimeSpan.FromMinutes(15));

        // Controllers and localization
        services.AddControllersWithViews()
            .AddNewtonsoftJson(options =>
            {
                options.SerializerSettings.DateTimeZoneHandling = DateTimeZoneHandling.Utc;
                options.SerializerSettings.ContractResolver = new DefaultContractResolver();
            })
            .AddApplicationPart(typeof(Startup).Assembly)
            .AddApplicationPart(typeof(UiStackLayoutViewModel).Assembly)
            .AddViewLocalization(LanguageViewLocationExpanderFormat.Suffix)
            .AddDataAnnotationsLocalization();
    }

    public void Configure(WebApplication app)
    {
        app.UseExceptionHandler("/Error/Code500");
        app.UseStatusCodePagesWithReExecute("/Error/Code{0}");
        app.UseStaticFiles();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapDefaultControllerRoute();
    }
}
