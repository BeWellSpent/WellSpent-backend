using System.Reflection;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace WellSpent.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        var thisAssembly = Assembly.GetExecutingAssembly();

        services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(thisAssembly));

        services.AddScoped<Countries.CountryService>();
        services.AddScoped<AppAttest.AppAttestService>();
        services.AddScoped<Changelog.ChangelogService>();
        services.AddScoped<Status.StatusBannerService>();
        services.AddScoped<Categories.CategoryService>();
        services.AddScoped<PaymentMethods.PaymentMethodService>();
        services.AddScoped<ExpenseAllocations.ExpenseAllocationService>();
        services.AddScoped<ExpenseSummary.ExpenseSummaryService>();
        services.AddScoped<Reports.ReportService>();
        services.AddScoped<Invites.InviteService>();
        services.AddScoped<Users.UserService>();
        services.AddScoped<Auth.AuthService>();
        services.AddScoped<TransactionReviews.TransactionReviewService>();
        services.AddScoped<Notifications.NotificationService>();
        services.AddScoped<FixedExpenses.FixedExpenseService>();
        services.AddScoped<Transactions.TransactionService>();
        services.AddScoped<Plaid.PlaidService>();
        services.AddScoped<Budgets.BudgetProfileService>();
        services.AddScoped<Budgets.BudgetPeopleService>();
        services.AddScoped<Budgets.IncomeService>();
        services.AddScoped<Budgets.SavingsService>();
        services.AddScoped<Budgets.BudgetPeriodService>();
        services.AddScoped<Common.VerificationMailer>();
        services.AddSingleton(_ => new AppAttest.AppAttestVerifier(AppAttest.AppAttestVerifier.LoadAppleRoot()));
        services.AddScoped<AppAttest.AppAttestGate>();
        services.AddScoped<Common.SuperuserGuard>();
        services.AddScoped<Common.BudgetAccessGuard>();
        services.AddScoped<Budgets.TaxReserveRecalculator>();
        services.AddScoped<Budgets.PeriodPlanSnapshotter>();
        services.AddScoped<Budgets.PaycheckPeriodTrigger>();
        services.AddScoped<Transactions.OwnTransferPairer>();
        services.AddScoped<Notifications.NotificationDispatcher>();
        services.AddScoped<Plaid.PlaidAccessGuard>();
        services.AddScoped<Plaid.PlaidPaymentMethodSync>();
        services.AddScoped<TransferSuggestions.TransferSuggestionService>();
        services.AddScoped<Plaid.PlaidSyncEngine>();
        services.AddScoped<Plaid.PlaidItemRemoval>();
        services.AddScoped<Plaid.Inactivity.InactivityRun>();
        services.AddSingleton<Plaid.PlaidItemSync>();

        return services;
    }
}
