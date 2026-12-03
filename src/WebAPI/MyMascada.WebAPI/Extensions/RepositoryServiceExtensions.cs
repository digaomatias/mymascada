using MyMascada.Application.Common.Interfaces;
using MyMascada.Infrastructure.Data;
using MyMascada.Infrastructure.Repositories;
using MyMascada.Infrastructure.Services;

namespace MyMascada.WebAPI.Extensions;

public static class RepositoryServiceExtensions
{
    public static IServiceCollection AddRepositories(this IServiceCollection services)
    {
        // Unit of work (DbContext transaction abstraction)
        services.AddScoped<IUnitOfWork, UnitOfWork>();

        // Core repositories
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IUserFeatureService, UserFeatureService>();
        services.AddScoped<ITransactionRepository, TransactionRepository>();
        services.AddScoped<IAccountRepository, AccountRepository>();
        services.AddScoped<ICategoryRepository, CategoryRepository>();
        services.AddScoped<ITransferRepository, TransferRepository>();
        services.AddScoped<ITransactionImportRepository, TransactionImportRepository>();
        services.AddScoped<IRefreshTokenRepository, RefreshTokenRepository>();
        services.AddScoped<IPasswordResetTokenRepository, PasswordResetTokenRepository>();
        services.AddScoped<IEmailVerificationTokenRepository, EmailVerificationTokenRepository>();

        // Reconciliation repositories
        services.AddScoped<IReconciliationRepository, ReconciliationRepository>();
        services.AddScoped<IReconciliationItemRepository, ReconciliationItemRepository>();
        services.AddScoped<IReconciliationAuditLogRepository, ReconciliationAuditLogRepository>();

        // Rules repositories
        services.AddScoped<ICategorizationRuleRepository, CategorizationRuleRepository>();
        services.AddScoped<IRuleSuggestionRepository, RuleSuggestionRepository>();

        // Categorization repositories
        services.AddScoped<ICategorizationCandidatesRepository, CategorizationCandidatesRepository>();
        services.AddScoped<IDuplicateExclusionRepository, DuplicateExclusionRepository>();

        // Budget repositories
        services.AddScoped<IBudgetRepository, BudgetRepository>();

        // Recurring pattern repositories
        services.AddScoped<IRecurringPatternRepository, RecurringPatternRepository>();

        // Recurring transaction repositories (user-created scheduled bills)
        services.AddScoped<IRecurringTransactionRepository, RecurringTransactionRepository>();

        // Waitlist repositories
        services.AddScoped<IWaitlistRepository, WaitlistRepository>();
        services.AddScoped<IInvitationCodeRepository, InvitationCodeRepository>();

        // Account sharing repositories
        services.AddScoped<IAccountShareRepository, AccountShareRepository>();

        // Chat repositories
        services.AddScoped<IChatMessageRepository, ChatMessageRepository>();

        // Goal repositories
        services.AddScoped<IGoalRepository, GoalRepository>();

        // Wallet repositories
        services.AddScoped<IWalletRepository, WalletRepository>();

        // Onboarding repositories
        services.AddScoped<IUserFinancialProfileRepository, UserFinancialProfileRepository>();

        // Dashboard nudge repositories
        services.AddScoped<IDashboardNudgeDismissalRepository, DashboardNudgeDismissalRepository>();

        // Notification repositories
        services.AddScoped<INotificationRepository, NotificationRepository>();
        services.AddScoped<INotificationPreferenceRepository, NotificationPreferenceRepository>();
        services.AddScoped<IUserDeviceRepository, UserDeviceRepository>();

        return services;
    }
}
