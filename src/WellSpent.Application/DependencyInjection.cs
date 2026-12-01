using System.Reflection;
using AutoMapper;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace WellSpent.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        var thisAssembly = Assembly.GetExecutingAssembly();

        services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(thisAssembly));

        services.AddSingleton<IMapper>(_ =>
        {
            var config = new MapperConfiguration(cfg => cfg.AddMaps(thisAssembly), NullLoggerFactory.Instance);
            return config.CreateMapper();
        });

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
        services.AddScoped<Plaid.PlaidSyncEngine>();
        services.AddSingleton<Plaid.PlaidItemSync>();

        return services;
    }
}
