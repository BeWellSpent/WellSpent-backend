using WellSpent.Application.Common;
using WellSpent.Application.FixedExpenses;
using WellSpent.Application.Reports;
using WellSpent.Domain.Entities;

namespace WellSpent.Application.ExpenseSummary;

/// <summary>
/// Turns an already-fetched ExpenseSummaryData into a GetExpenseSummaryDto.
/// Does no I/O — every method here is pure, mirroring Go's
/// expenseSummaryCalculator exactly (including its three-tier planned-total
/// fallback chain and the Plan-vs-Overview visibility rules), modulo one
/// simplification: Go sums onto an int64-nanos scale specifically to avoid a
/// lossy float64 intermediate; C#'s decimal is already exact, so every total
/// here is summed as a plain decimal.
/// </summary>
public sealed class ExpenseSummaryCalculator
{
    private readonly ExpenseSummaryData _data;

    // Per-category / per-(category,person) actual spend.
    private readonly Dictionary<int, decimal> _actualByCat = new();
    private readonly Dictionary<(int CatId, int PersonId), decimal> _actualByPersonCat = new();
    private decimal _uncategorized;

    // Per-person spend (savings and uncategorized included) for the Home person cards; no person = unattributed.
    private readonly Dictionary<int, decimal> _spentByPerson = new();
    private decimal _unattributedSpent;

    // Per-person Fixed transactions, savings excluded: paid actual and unpaid planned per category, and unpaid in total.
    private readonly Dictionary<(int CatId, int PersonId), decimal> _fixedPaidByPersonCat = new();
    private readonly Dictionary<(int CatId, int PersonId), decimal> _fixedUnpaidByPersonCat = new();
    private readonly Dictionary<int, decimal> _fixedToPayByPerson = new();

    // Tier 1: allocations.
    private readonly Dictionary<int, decimal> _allocByCat = new();
    private readonly Dictionary<(int CatId, int PersonId), decimal> _allocByPersonCat = new();
    private readonly HashSet<int> _catIdsWithAlloc = new();

    // Tier 2: Fixed transactions due (spawned) this period.
    private readonly Dictionary<int, decimal> _fixedDueByCat = new();
    private decimal _fixedDueTotal;
    private readonly HashSet<Guid> _dueFixedExpenseIds = new();

    // Planned amounts with no person, per category, for the Plan's "Shared" line.
    private readonly Dictionary<int, decimal> _allocUnattributedByCat = new();
    private readonly Dictionary<int, decimal> _fixedDueUnattributedByCat = new();
    private decimal _savingsUnattributed;
    private readonly Dictionary<(int CatId, int PersonId), decimal> _fixedDueByPersonCat = new();

    // Active Fixed expense templates not yet due this period — informational
    // only, never a planned-total tier and never part of any aggregate (an
    // obligation that isn't due yet isn't owed against this period).
    private readonly Dictionary<int, decimal> _notDueFixedByCat = new();
    private readonly Dictionary<int, DateOnly> _notDueNextDueByCat = new();
    private readonly HashSet<int> _fixedExpenseCatIds = new();

    // Savings: system-managed category, amount is the sum of savings source
    // amounts regardless of allocations/fixed expenses.
    private decimal _savingsTotal;
    private readonly Dictionary<int, decimal> _savingsByPerson = new();

    // total_actual split by transaction type, under the same filter.
    private decimal _fixedActual;
    private decimal _variableActual;

    // Variable transactions that pushed their category past plannedTotal.
    private readonly List<Guid> _overBudgetTxIds = new();

    private readonly Dictionary<Guid, int> _pmPersonMap = new();

    // Actual income: sum of non-excluded Income-category transactions assigned to this period.
    private decimal _actualIncomeTotal;
    private readonly Dictionary<int, decimal> _actualIncomeByPerson = new();

    public ExpenseSummaryCalculator(ExpenseSummaryData data)
    {
        _data = data;
        ComputePersonMap();
        ComputeActuals();
        ComputePlannedTiers();
        ComputeSavings();
        ComputeActualIncome();
        // Depends on both planned tiers and savings, so it runs last.
        ComputeOverBudget();
    }

    private void ComputePersonMap()
    {
        foreach (var pm in _data.PaymentMethods)
        {
            if (pm.BudgetPersonId is { } personId) _pmPersonMap[pm.Id] = personId;
        }
    }

    /// <summary>Sums each already-exclusion-filtered transaction's actual amount by category (and by person+category). Unpaid Fixed transactions don't count as spent yet; uncategorized transactions accumulate separately rather than being dropped.</summary>
    private void ComputeActuals()
    {
        foreach (var tx in _data.Transactions)
        {
            if (SpendFilter.IsUnpaidFixed(tx)) continue;
            var amt = tx.Amount;
            var isSavings = tx.CategoryId is { } sc && IsSavingsCategory(sc);
            // Split before the uncategorized branch, so the two halves still sum to total_actual when a transaction has no category. Savings excluded — it's an allocation, not an expense (issue #94).
            if (!isSavings)
            {
                if (SpendFilter.IsFixed(tx)) _fixedActual += amt; else _variableActual += amt;
            }

            if (tx.PaymentMethodId is { } spenderPmId && _pmPersonMap.TryGetValue(spenderPmId, out var spender))
                _spentByPerson[spender] = _spentByPerson.GetValueOrDefault(spender) + amt;
            else
                _unattributedSpent += amt;

            if (tx.CategoryId is not { } catId)
            {
                _uncategorized += amt;
                continue;
            }
            _actualByCat[catId] = _actualByCat.GetValueOrDefault(catId) + amt;
            if (tx.PaymentMethodId is { } pmId && _pmPersonMap.TryGetValue(pmId, out var personId))
            {
                var key = (catId, personId);
                _actualByPersonCat[key] = _actualByPersonCat.GetValueOrDefault(key) + amt;
                if (!isSavings && SpendFilter.IsFixed(tx))
                    _fixedPaidByPersonCat[key] = _fixedPaidByPersonCat.GetValueOrDefault(key) + amt;
            }
        }
    }

    /// <summary>Builds all three planned-amount fallback tiers: allocations, Fixed transactions due this period, and active Fixed expense templates not yet due.</summary>
    private void ComputePlannedTiers()
    {
        foreach (var a in _data.Allocations)
        {
            _allocByCat[a.CategoryId] = _allocByCat.GetValueOrDefault(a.CategoryId) + a.PlannedAmount;
            _catIdsWithAlloc.Add(a.CategoryId);
            if (a.BudgetPersonId is { } personId)
            {
                var key = (a.CategoryId, personId);
                _allocByPersonCat[key] = _allocByPersonCat.GetValueOrDefault(key) + a.PlannedAmount;
            }
            else
            {
                _allocUnattributedByCat[a.CategoryId] = _allocUnattributedByCat.GetValueOrDefault(a.CategoryId) + a.PlannedAmount;
            }
        }

        // Which templates already have a bill spawned into this period.
        // Tracked per template rather than per category because a category
        // routinely holds both a monthly bill and an annual one.
        foreach (var tx in _data.Transactions)
        {
            if (!SpendFilter.IsFixed(tx)) continue;
            // Recorded before the category check: a spawned transaction
            // proves its template is owed this period whether or not it
            // carries a category.
            if (tx.FixedExpenseId is { } feId) _dueFixedExpenseIds.Add(feId);
            _fixedDueTotal += tx.PlannedAmount;
            if (!tx.IsPaid && !(tx.CategoryId is { } fc && IsSavingsCategory(fc))
                && tx.PaymentMethodId is { } duePmId && _pmPersonMap.TryGetValue(duePmId, out var duePerson))
            {
                _fixedToPayByPerson[duePerson] = _fixedToPayByPerson.GetValueOrDefault(duePerson) + tx.PlannedAmount;
                if (tx.CategoryId is { } dueCat)
                    _fixedUnpaidByPersonCat[(dueCat, duePerson)] = _fixedUnpaidByPersonCat.GetValueOrDefault((dueCat, duePerson)) + tx.PlannedAmount;
            }
            if (tx.CategoryId is not { } catId) continue;

            _fixedDueByCat[catId] = _fixedDueByCat.GetValueOrDefault(catId) + tx.PlannedAmount;
            if (tx.PaymentMethodId is { } pmId && _pmPersonMap.TryGetValue(pmId, out var personId))
            {
                var key = (catId, personId);
                _fixedDueByPersonCat[key] = _fixedDueByPersonCat.GetValueOrDefault(key) + tx.PlannedAmount;
            }
            else
            {
                _fixedDueUnattributedByCat[catId] = _fixedDueUnattributedByCat.GetValueOrDefault(catId) + tx.PlannedAmount;
            }
        }

        foreach (var fe in _data.ActiveFixedExpenses)
        {
            if (fe.CategoryId is not { } catId) continue;
            _fixedExpenseCatIds.Add(catId);
            // Skip this template only if *its own* bill is due this period —
            // not every template in a category that has one due (that used
            // to silently swallow an upcoming annual bill sharing a category
            // with a monthly one).
            if (_dueFixedExpenseIds.Contains(fe.Id)) continue;

            _notDueFixedByCat[catId] = _notDueFixedByCat.GetValueOrDefault(catId) + fe.PlannedAmount;
            // Earliest wins: several templates can share a category, and the
            // caption answers "when does this category next cost me anything".
            var due = FixedExpenseScheduling.NextDueDate(fe, _data.Now);
            if (!_notDueNextDueByCat.TryGetValue(catId, out var existing) || due < existing)
            {
                _notDueNextDueByCat[catId] = due;
            }
        }
    }

    private void ComputeSavings()
    {
        foreach (var ss in _data.SavingsSources)
        {
            _savingsTotal += ss.Amount;
            if (ss.BudgetPersonId is { } personId)
            {
                _savingsByPerson[personId] = _savingsByPerson.GetValueOrDefault(personId) + ss.Amount;
            }
            else
            {
                _savingsUnattributed += ss.Amount;
            }
        }
    }

    /// <summary>Sums actual income the same way ComputeActuals sums spend: unattributed (no payment method, or a method with no person) still counts in the total but not in any person's line.</summary>
    private void ComputeActualIncome()
    {
        // Money in is stored negative (Plaid's sign, and the app's own "Money In"), so income is the negated amount.
        foreach (var tx in _data.IncomeTransactions)
        {
            var received = -tx.Amount;
            _actualIncomeTotal += received;
            if (tx.PaymentMethodId is { } pmId && _pmPersonMap.TryGetValue(pmId, out var personId))
                _actualIncomeByPerson[personId] = _actualIncomeByPerson.GetValueOrDefault(personId) + received;
        }
    }

    private bool IsSavingsCategory(int catId) => _data.SavingsCategoryId == catId;

    /// <summary>
    /// Savings sums its sources. Otherwise each owner (a person, or no one)
    /// gets their manual amount if they have one, else their fixed transactions
    /// due this period, and the category is the sum — one person's manual
    /// amount never hides another's fixed bills. A not-yet-due template is not
    /// a fallback; it reports separately via NotDuePlannedTotal.
    /// </summary>
    private decimal PlannedTotal(int catId)
    {
        if (IsSavingsCategory(catId)) return _savingsTotal;
        return UnattributedPlannedTotal(catId) + OwnersOf(catId).Sum(personId => PlannedTotalForPerson(catId, personId));
    }

    /// <summary>The people with an allocation or a due fixed transaction in this category.</summary>
    private IEnumerable<int> OwnersOf(int catId) =>
        _allocByPersonCat.Keys.Concat(_fixedDueByPersonCat.Keys).Where(k => k.CatId == catId).Select(k => k.PersonId).Distinct();

    /// <summary>Fixed transactions whose owner has no manual amount here, so they add to it rather than sit inside it.</summary>
    private decimal FixedOutsideManual(int catId)
    {
        var total = _allocUnattributedByCat.GetValueOrDefault(catId) == 0 ? _fixedDueUnattributedByCat.GetValueOrDefault(catId) : 0m;
        foreach (var personId in OwnersOf(catId))
        {
            if (_allocByPersonCat.GetValueOrDefault((catId, personId)) == 0)
                total += _fixedDueByPersonCat.GetValueOrDefault((catId, personId));
        }
        return total;
    }

    /// <summary>PlannedTotalForPerson's rule for the planned amounts that belong to nobody.</summary>
    private decimal UnattributedPlannedTotal(int catId)
    {
        if (IsSavingsCategory(catId)) return _savingsUnattributed;
        if (_allocUnattributedByCat.TryGetValue(catId, out var alloc) && alloc != 0) return alloc;
        return _fixedDueUnattributedByCat.GetValueOrDefault(catId);
    }

    private decimal PlannedTotalForPerson(int catId, int personId)
    {
        if (IsSavingsCategory(catId)) return _savingsByPerson.GetValueOrDefault(personId);
        if (_allocByPersonCat.TryGetValue((catId, personId), out var alloc) && alloc != 0) return alloc;
        return _fixedDueByPersonCat.GetValueOrDefault((catId, personId));
    }

    /// <summary>
    /// Flags the variable transactions that pushed their category past its
    /// plan, walking each category chronologically and marking every
    /// transaction from the point the running total first crosses the plan
    /// onward — not every transaction in an over-budget category. The
    /// baseline is PlannedTotal, the same per-category figure this response
    /// already reports. Received transactions (negative amounts) never flag.
    /// </summary>
    private void ComputeOverBudget()
    {
        var byCat = new Dictionary<int, List<Transaction>>();
        foreach (var tx in _data.Transactions)
        {
            if (SpendFilter.IsFixed(tx) || tx.CategoryId is not { } catId) continue;
            if (!byCat.TryGetValue(catId, out var list)) byCat[catId] = list = new List<Transaction>();
            list.Add(tx);
        }

        foreach (var (catId, txs) in byCat)
        {
            var planned = PlannedTotal(catId);
            // Sorted for a stable answer: two transactions on the same day
            // have no inherent order, so ID breaks the tie the same way on
            // every call.
            txs.Sort((a, b) =>
            {
                var cmp = Nullable.Compare(a.Date, b.Date);
                return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
            });
            decimal running = 0;
            foreach (var tx in txs)
            {
                running += tx.Amount;
                if (running > planned && tx.Amount > 0) _overBudgetTxIds.Add(tx.Id);
            }
        }
        _overBudgetTxIds.Sort();
    }

    /// <summary>Both null when nothing is pending, so the wire stays empty for the common case.</summary>
    private (Money? Amount, DateOnly? NextDue) NotDueSummary(int catId)
    {
        var amount = _notDueFixedByCat.GetValueOrDefault(catId);
        if (amount == 0) return (null, null);
        _notDueNextDueByCat.TryGetValue(catId, out var due);
        return (Money.FromDecimal(amount), due == default ? null : due);
    }

    /// <summary>The union of every category ID any source references — the candidate set both BuildPlanCategories and BuildOverviewCategories filter down from.</summary>
    private List<int> AllCategoryIds()
    {
        var seen = new HashSet<int>();
        foreach (var id in _actualByCat.Keys) seen.Add(id);
        foreach (var id in _allocByCat.Keys) seen.Add(id);
        foreach (var id in _fixedDueByCat.Keys) seen.Add(id);
        foreach (var id in _notDueFixedByCat.Keys) seen.Add(id);
        if (_data.SavingsCategoryId is { } savingsCatId && _data.SavingsSources.Count > 0) seen.Add(savingsCatId);
        return seen.ToList();
    }

    private List<PersonExpenseSummaryDto> BuildPersonBreakdowns(int catId)
    {
        var result = new List<PersonExpenseSummaryDto>();
        foreach (var p in _data.People)
        {
            var planned = PlannedTotalForPerson(catId, p.Id);
            var actual = _actualByPersonCat.GetValueOrDefault((catId, p.Id));
            if (planned == 0 && actual == 0) continue;
            result.Add(new PersonExpenseSummaryDto(p.Id, Money.FromDecimal(planned), Money.FromDecimal(actual)));
        }
        return result;
    }

    /// <summary>
    /// The Expense Plan tab's category rows (visible if allocated, due this
    /// period, or templated regardless of due status; sorted by planned
    /// descending) plus total_committed. A not-yet-due template keeps its
    /// row visible but contributes a planned total of zero, carrying its
    /// amount in NotDuePlannedTotal instead — so total_committed is exactly
    /// the sum of the rows above it.
    /// </summary>
    private (List<CategoryExpenseSummaryDto> Categories, decimal TotalCommitted, decimal TotalCommittedIncludingSavings) BuildPlanCategories()
    {
        var categories = new List<CategoryExpenseSummaryDto>();
        decimal totalCommitted = 0, totalCommittedIncludingSavings = 0;
        foreach (var catId in AllCategoryIds())
        {
            var hasSavingsSources = IsSavingsCategory(catId) && _data.SavingsSources.Count > 0;
            var visible = _catIdsWithAlloc.Contains(catId) || hasSavingsSources ||
                _fixedDueByCat.GetValueOrDefault(catId) != 0 || _fixedExpenseCatIds.Contains(catId);
            if (!visible) continue;

            var planned = PlannedTotal(catId);
            var (notDue, nextDue) = NotDueSummary(catId);
            // The two inputs behind `planned`, so a client can say where it came from. Savings is neither.
            var allocated = IsSavingsCategory(catId) ? 0m : _allocByCat.GetValueOrDefault(catId);
            var fixedDue = IsSavingsCategory(catId) ? 0m : _fixedDueByCat.GetValueOrDefault(catId);
            var fixedOutside = IsSavingsCategory(catId) ? 0m : FixedOutsideManual(catId);
            categories.Add(new CategoryExpenseSummaryDto(
                catId, Money.FromDecimal(planned), null, false, BuildPersonBreakdowns(catId), notDue, nextDue,
                allocated != 0 ? Money.FromDecimal(allocated) : null,
                fixedDue != 0 ? Money.FromDecimal(fixedDue) : null,
                fixedOutside != 0 ? Money.FromDecimal(fixedOutside) : null));
            // Savings is an allocation, not an expense (issue #94) — kept out of totalCommitted, folded into the *IncludingSavings twin.
            if (!IsSavingsCategory(catId)) totalCommitted += planned;
            totalCommittedIncludingSavings += planned;
        }
        categories.Sort((a, b) => b.PlannedTotal.ToDecimal().CompareTo(a.PlannedTotal.ToDecimal()));
        return (categories, totalCommitted, totalCommittedIncludingSavings);
    }

    /// <summary>
    /// The Expense Overview tab's category rows (visible if there's actual
    /// spend OR any plan; sorted by actual descending) plus total_planned,
    /// total_actual, total_over_budget, and total_unplanned. A category
    /// whose only obligation is a not-yet-due template is absent here — it
    /// has no actual spend and no plan, a 0/0 row on a tab about what was
    /// actually spent. It still appears on the Plan tab.
    /// </summary>
    private (List<CategoryExpenseSummaryDto> Categories, decimal TotalPlanned, decimal TotalActual, decimal TotalOverBudget, decimal TotalUnplanned, decimal TotalPlannedIncludingSavings, decimal TotalActualIncludingSavings) BuildOverviewCategories()
    {
        var categories = new List<CategoryExpenseSummaryDto>();
        decimal totalPlanned = 0, totalActual = _uncategorized, totalOverBudget = 0, totalUnplanned = _uncategorized;
        decimal totalPlannedIncludingSavings = 0, totalActualIncludingSavings = _uncategorized;

        foreach (var catId in AllCategoryIds())
        {
            var hasSavingsSources = IsSavingsCategory(catId) && _data.SavingsSources.Count > 0;
            var visible = _actualByCat.GetValueOrDefault(catId) != 0 || _catIdsWithAlloc.Contains(catId) ||
                hasSavingsSources || _fixedDueByCat.GetValueOrDefault(catId) != 0;
            if (!visible) continue;

            var planned = PlannedTotal(catId);
            var actual = _actualByCat.GetValueOrDefault(catId);
            var isOver = planned > 0 && actual > planned;

            categories.Add(new CategoryExpenseSummaryDto(
                catId, Money.FromDecimal(planned), Money.FromDecimal(actual), isOver, BuildPersonBreakdowns(catId), null, null));

            // Savings is an allocation, not an expense (issue #94) — kept out of totalPlanned/totalActual, folded into the *IncludingSavings twins.
            if (!IsSavingsCategory(catId))
            {
                totalPlanned += planned;
                totalActual += actual;
                if (planned <= 0) totalUnplanned += actual;
                else if (actual > planned) totalOverBudget += actual - planned;
            }
            totalPlannedIncludingSavings += planned;
            totalActualIncludingSavings += actual;
        }
        categories.Sort((a, b) => b.ActualTotal!.Value.ToDecimal().CompareTo(a.ActualTotal!.Value.ToDecimal()));
        return (categories, totalPlanned, totalActual, totalOverBudget, totalUnplanned, totalPlannedIncludingSavings, totalActualIncludingSavings);
    }

    /// <summary>One entry per person in the data (already just the caller under focused view), including people with no activity.</summary>
    private List<PersonPeriodSummaryDto> BuildPeople()
    {
        var categoryIds = AllCategoryIds();
        return _data.People.Select(p =>
        {
            var planned = categoryIds.Sum(catId => PlannedTotalForPerson(catId, p.Id));
            var saved = _data.SavingsCategoryId is { } savingsCatId ? _actualByPersonCat.GetValueOrDefault((savingsCatId, p.Id)) : 0m;
            var incomePlanned = _data.IncomeSources.Where(s => s.BudgetPersonId == p.Id).Sum(s => s.DefaultAmount);
            var savedPlanned = _savingsByPerson.GetValueOrDefault(p.Id);
            var spent = _spentByPerson.GetValueOrDefault(p.Id);
            var (plannedSpent, overPlan) = PlanUsed(categoryIds, p.Id);
            var expenses = spent - saved;
            var unplanned = expenses - plannedSpent - overPlan;
            var fixedToPay = _fixedToPayByPerson.GetValueOrDefault(p.Id);
            var (cardsCharged, cardsPaid, cardsOwedChange) = CardActivity(p.Id);
            return new PersonPeriodSummaryDto(
                p.Id,
                Money.FromDecimal(spent), Money.FromDecimal(planned),
                Money.FromDecimal(saved), Money.FromDecimal(savedPlanned),
                Money.FromDecimal(_actualIncomeByPerson.GetValueOrDefault(p.Id)), Money.FromDecimal(incomePlanned),
                Money.FromDecimal(planned - savedPlanned), Money.FromDecimal(incomePlanned - planned), Money.FromDecimal(spent - saved),
                Money.FromDecimal(plannedSpent), Money.FromDecimal(expenses - plannedSpent),
                Money.FromDecimal(overPlan), Money.FromDecimal(unplanned), Money.FromDecimal(fixedToPay),
                // Planned savings is optional, so it never makes a person short.
                Money.FromDecimal(incomePlanned - spent - fixedToPay),
                cardsCharged, cardsPaid, cardsOwedChange);
        }).ToList();
    }

    /// <summary>What went on this person's credit cards and what was paid toward them, from the same flow totals Reports uses. Null when they have no card.</summary>
    private (Money? Charged, Money? Paid, Money? OwedChange) CardActivity(int personId)
    {
        var cards = _data.PaymentMethods.Where(pm => pm.BudgetPersonId == personId && pm.PaymentTypeId == FlowTotals.CreditPaymentTypeId)
            .Select(pm => pm.Id).ToHashSet();
        if (cards.Count == 0) return (null, null, null);
        var mine = _data.AllTransactions.Where(t => t.PaymentMethodId is { } id && _pmPersonMap.TryGetValue(id, out var owner) && owner == personId);
        var totals = FlowTotals.Compute(mine, cards);
        return (totals.CardsCharged, totals.PaidToCards, totals.CardsOwedChange);
    }

    /// <summary>Per planned category: paid fixed counts first at its real amount, unpaid fixed reserves its plan, other spending fills the rest; the excess is over plan.</summary>
    private (decimal Used, decimal Over) PlanUsed(List<int> categoryIds, int personId)
    {
        decimal used = 0, over = 0;
        foreach (var catId in categoryIds)
        {
            if (IsSavingsCategory(catId)) continue;
            var plan = PlannedTotalForPerson(catId, personId);
            if (plan <= 0) continue;
            var actual = _actualByPersonCat.GetValueOrDefault((catId, personId));
            var fixedPaid = _fixedPaidByPersonCat.GetValueOrDefault((catId, personId));
            var fixedUsed = Math.Min(fixedPaid, plan);
            var room = Math.Max(0m, plan - fixedUsed - _fixedUnpaidByPersonCat.GetValueOrDefault((catId, personId)));
            var catUsed = fixedUsed + Math.Min(actual - fixedPaid, room);
            used += catUsed;
            over += actual - catUsed;
        }
        return (used, over);
    }

    public GetExpenseSummaryDto Response()
    {
        var (planCategories, totalCommitted, totalCommittedIncludingSavings) = BuildPlanCategories();
        var (overviewCategories, totalPlanned, totalActual, totalOverBudget, totalUnplanned,
            totalPlannedIncludingSavings, totalActualIncludingSavings) = BuildOverviewCategories();

        var incomeFromSources = _data.IncomeSources.Sum(s => s.DefaultAmount);
        var incomeFromEntries = _data.IncomeEntries.Sum(e => e.Amount);
        var savingsActual = _data.SavingsCategoryId is { } savingsCatId ? _actualByCat.GetValueOrDefault(savingsCatId) : 0m;

        var actualIncomeByPerson = _actualIncomeByPerson
            .Select(kv => new PersonActualIncomeDto(kv.Key, Money.FromDecimal(kv.Value)))
            .ToList();

        return new GetExpenseSummaryDto(
            Money.FromDecimal(incomeFromSources), Money.FromDecimal(incomeFromEntries),
            Money.FromDecimal(totalCommitted), Money.FromDecimal(totalPlanned), Money.FromDecimal(totalActual),
            Money.FromDecimal(_uncategorized), Money.FromDecimal(totalOverBudget), Money.FromDecimal(totalUnplanned),
            Money.FromDecimal(incomeFromSources - totalCommitted), Money.FromDecimal(incomeFromEntries - totalActual),
            Money.FromDecimal(incomeFromEntries - totalPlanned),
            planCategories, overviewCategories,
            Money.FromDecimal(_fixedActual), Money.FromDecimal(_variableActual), _overBudgetTxIds,
            Money.FromDecimal(totalCommittedIncludingSavings), Money.FromDecimal(totalPlannedIncludingSavings),
            Money.FromDecimal(totalActualIncludingSavings), Money.FromDecimal(_savingsTotal), Money.FromDecimal(savingsActual),
            // Savings that actually left the account are gone, so the remainder subtracts them too; subtracting expenses only overstated what is left.
            Money.FromDecimal(_actualIncomeTotal), Money.FromDecimal(_actualIncomeTotal - totalActualIncludingSavings), actualIncomeByPerson,
            Money.FromDecimal(incomeFromSources - totalCommittedIncludingSavings),
            BuildPeople(), Money.FromDecimal(_unattributedSpent),
            Money.FromDecimal(AllCategoryIds().Sum(UnattributedPlannedTotal)), Money.FromDecimal(_fixedDueTotal), _dueFixedExpenseIds.ToList());
    }
}
