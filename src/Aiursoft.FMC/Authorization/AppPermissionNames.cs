namespace Aiursoft.FMC.Authorization;

/// <summary>
/// Defines all permission keys as constants. This is the single source of truth.
/// </summary>
public static class AppPermissionNames
{
    // User Management
    public const string CanReadUsers = nameof(CanReadUsers);
    public const string CanDeleteUsers = nameof(CanDeleteUsers);
    public const string CanAddUsers = nameof(CanAddUsers);
    public const string CanEditUsers = nameof(CanEditUsers);
    public const string CanAssignRoleToUser = nameof(CanAssignRoleToUser);

    // Role Management
    public const string CanReadRoles = nameof(CanReadRoles);
    public const string CanDeleteRoles = nameof(CanDeleteRoles);
    public const string CanAddRoles = nameof(CanAddRoles);
    public const string CanEditRoles = nameof(CanEditRoles);

    // Permission Management
    public const string CanReadPermissions = nameof(CanReadPermissions);

    // System Management
    public const string CanViewSystemContext = nameof(CanViewSystemContext);
    public const string CanRebootThisApp = nameof(CanRebootThisApp);
    public const string CanViewBackgroundJobs = nameof(CanViewBackgroundJobs);
    public const string CanManageGlobalSettings = nameof(CanManageGlobalSettings);

    // FMC Finance & Project Operations
    public const string CanViewProjectFinance = nameof(CanViewProjectFinance);
    public const string CanManageProjects = nameof(CanManageProjects);
    public const string CanCreateVoucherDrafts = nameof(CanCreateVoucherDrafts);
    public const string CanPostVouchers = nameof(CanPostVouchers);
    public const string CanManageAssets = nameof(CanManageAssets);
    public const string CanUseFinanceAgent = nameof(CanUseFinanceAgent);
    public const string CanViewConfidentialPayroll = nameof(CanViewConfidentialPayroll);
    public const string CanViewStatutoryReports = nameof(CanViewStatutoryReports);
    public const string CanExportCompliancePackage = nameof(CanExportCompliancePackage);
    public const string CanViewExecutiveDashboard = nameof(CanViewExecutiveDashboard);
    public const string CanManagePayroll = nameof(CanManagePayroll);
    public const string CanReopenClosedPeriod = nameof(CanReopenClosedPeriod);
    public const string CanManageAccounts = nameof(CanManageAccounts);
}
