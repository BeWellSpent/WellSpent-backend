using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using WellSpent.Application.Abstractions;
using WellSpent.Application.Budgets;
using WellSpent.Application.Configuration;
using WellSpent.Application.Notifications;
using WellSpent.Domain.Abstractions;

namespace WellSpent.Application.Tests.Budgets;

/// <summary>Builds the real trigger over the caller's mocked repositories, the way the DI container would.</summary>
internal static class PaycheckTriggerFactory
{
    public static PaycheckPeriodTrigger Create(
        IBudgetProfileRepository budgets, ITransactionRepository transactions, IFixedExpenseRepository fixedExpenses, IUserRepository users) =>
        new(budgets, transactions, fixedExpenses,
            new TaxReserveRecalculator(budgets, users, NullLogger<TaxReserveRecalculator>.Instance),
            new PeriodPlanSnapshotter(budgets, transactions, Substitute.For<IExpenseAllocationRepository>(), fixedExpenses,
                Substitute.For<IBudgetPeriodPlanRepository>(), NullLogger<PeriodPlanSnapshotter>.Instance),
            new NotificationDispatcher(Substitute.For<INotificationRepository>(), budgets, users, Substitute.For<IPushSender>(), transactions,
                Substitute.For<IExpenseAllocationRepository>(), Substitute.For<IEmailSender>(), Options.Create(new AuthOptions()), NullLogger<NotificationDispatcher>.Instance),
            NullLogger<PaycheckPeriodTrigger>.Instance);
}
