using System.Diagnostics.CodeAnalysis;
using Aiursoft.DbTools;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.FMC.Entities;

[ExcludeFromCodeCoverage]
public abstract class TemplateDbContext(DbContextOptions options) : IdentityDbContext<User>(options), ICanMigrate
{
    public DbSet<GlobalSetting> GlobalSettings => Set<GlobalSetting>();

    // A. Double-Entry Ledger Core (4 Tables)
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<Voucher> Vouchers => Set<Voucher>();
    public DbSet<VoucherEntry> VoucherEntries => Set<VoucherEntry>();
    public DbSet<VoucherAttachment> VoucherAttachments => Set<VoucherAttachment>();

    // B. Lead-to-Project Dimensional Tags & Three-Layer Budget Model (3 Tables)
    public DbSet<ProjectTag> ProjectTags => Set<ProjectTag>();
    public DbSet<ProjectBudgetLine> ProjectBudgetLines => Set<ProjectBudgetLine>();
    public DbSet<ProjectBudgetRevision> ProjectBudgetRevisions => Set<ProjectBudgetRevision>();

    // C. Hardware Lifecycle Register, Confidential Payroll Slips & Period Locking (3 Tables)
    public DbSet<AssetRegisterItem> AssetRegisterItems => Set<AssetRegisterItem>();
    public DbSet<PayrollSlip> PayrollSlips => Set<PayrollSlip>();
    public DbSet<AccountingPeriodLock> AccountingPeriodLocks => Set<AccountingPeriodLock>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<Account>(entity =>
        {
            entity.HasIndex(e => e.Code).IsUnique();
            entity.HasOne(e => e.Parent)
                .WithMany(e => e.Children)
                .HasForeignKey(e => e.ParentId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<Voucher>(entity =>
        {
            entity.HasIndex(e => e.WordNo).IsUnique();
            entity.HasIndex(e => new { e.AccountingPeriod, e.Status });
            entity.HasOne(e => e.ReversedVoucher)
                .WithMany()
                .HasForeignKey(e => e.ReversedVoucherId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.CreatedByUser)
                .WithMany()
                .HasForeignKey(e => e.CreatedByUserId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.PostedByUser)
                .WithMany()
                .HasForeignKey(e => e.PostedByUserId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<VoucherEntry>(entity =>
        {
            entity.HasIndex(e => new { e.VoucherId, e.LineNo }).IsUnique();
            entity.HasIndex(e => new { e.AccountId, e.ProjectTagId });
            entity.HasIndex(e => e.InvoiceNo);
            entity.HasIndex(e => e.DueDate);
            entity.HasOne(e => e.Voucher)
                .WithMany(v => v.Entries)
                .HasForeignKey(e => e.VoucherId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Account)
                .WithMany(a => a.VoucherEntries)
                .HasForeignKey(e => e.AccountId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.ProjectTag)
                .WithMany(p => p.VoucherEntries)
                .HasForeignKey(e => e.ProjectTagId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<VoucherAttachment>(entity =>
        {
            entity.HasIndex(e => e.Sha256);
            entity.HasOne(e => e.Voucher)
                .WithMany(v => v.Attachments)
                .HasForeignKey(e => e.VoucherId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<ProjectTag>(entity =>
        {
            entity.HasIndex(e => e.Code).IsUnique();
            entity.HasIndex(e => new { e.Stage, e.IsArchived });
            entity.HasOne(e => e.ManagerUser)
                .WithMany()
                .HasForeignKey(e => e.ManagerUserId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<ProjectBudgetLine>(entity =>
        {
            entity.HasIndex(e => new { e.ProjectTagId, e.Category });
            entity.HasOne(e => e.ProjectTag)
                .WithMany(p => p.BudgetLines)
                .HasForeignKey(e => e.ProjectTagId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<ProjectBudgetRevision>(entity =>
        {
            entity.HasIndex(e => new { e.ProjectBudgetLineId, e.EffectiveDate });
            entity.HasOne(e => e.ProjectBudgetLine)
                .WithMany(l => l.Revisions)
                .HasForeignKey(e => e.ProjectBudgetLineId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.CreatedByUser)
                .WithMany()
                .HasForeignKey(e => e.CreatedByUserId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<AssetRegisterItem>(entity =>
        {
            entity.HasIndex(e => new { e.State, e.ProjectTagId });
            entity.HasOne(e => e.PurchaseVoucher)
                .WithMany(v => v.PurchasedAssets)
                .HasForeignKey(e => e.PurchaseVoucherId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.StateChangedVoucher)
                .WithMany(v => v.StateChangedAssets)
                .HasForeignKey(e => e.StateChangedVoucherId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.ProjectTag)
                .WithMany(p => p.Assets)
                .HasForeignKey(e => e.ProjectTagId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<PayrollSlip>(entity =>
        {
            entity.HasIndex(e => new { e.AccountingPeriod, e.EmployeeUserId });
            entity.HasOne(e => e.EmployeeUser)
                .WithMany()
                .HasForeignKey(e => e.EmployeeUserId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Voucher)
                .WithMany(v => v.PayrollSlips)
                .HasForeignKey(e => e.VoucherId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<AccountingPeriodLock>(entity =>
        {
            entity.HasIndex(e => e.Period).IsUnique();
            entity.HasOne(e => e.ClosedByUser)
                .WithMany()
                .HasForeignKey(e => e.ClosedByUserId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.ReopenedByUser)
                .WithMany()
                .HasForeignKey(e => e.ReopenedByUserId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }

    public virtual Task MigrateAsync(CancellationToken cancellationToken) =>
        Database.MigrateAsync(cancellationToken);

    public virtual Task<bool> CanConnectAsync() =>
        Database.CanConnectAsync();
}
