using Dapper;
using Npgsql;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Infrastructure.Persistence;

public sealed class BudgetProfileRepository(NpgsqlDataSource dataSource) : IBudgetProfileRepository
{
    private const string ProfileCols = SqlColumns.BudgetProfile;
    private const string PersonCols = SqlColumns.BudgetPerson;
    private const string PeriodCols = SqlColumns.BudgetPeriod;
    private const string IncomeCols = SqlColumns.IncomeSource;
    private const string EntryCols = SqlColumns.IncomeEntry;
    private const string SavingsCols = SqlColumns.SavingsSource;

    // ── Profile ──
    private const string ProfilesByUserSql = "select " + ProfileCols + " from budget_profile where user_id = @userId order by created_at desc";
    private const string ProfilesByUserOrMemberSql =
        "select " + ProfileCols + " from budget_profile p where user_id = @userId or exists " +
        "(select 1 from budget_to_profile_mapping m where m.budget_profile_id = p.id and m.user_id = @userId and m.is_active) order by created_at desc";
    private const string ProfileByIdSql = "select " + ProfileCols + " from budget_profile where id = @id";
    private const string ProfileNameExistsSql = "select exists (select 1 from budget_profile where name = @name and user_id = @userId)";
    private const string CreateProfileSql =
        "insert into budget_profile (user_id, name, cycle, country_code, auto_update_planned_amount, period_mode, period_close_day) " +
        "values (@userId, @name, @cycle, @countryCode, @autoUpdatePlannedAmount, @periodMode, @periodCloseDay) returning " + ProfileCols;
    private const string UpdateProfileSql = "update budget_profile set name = @name, cycle = @cycle where id = @id returning " + ProfileCols;
    private const string SetAutoUpdateSql = "update budget_profile set auto_update_planned_amount = @enabled where id = @id returning " + ProfileCols;
    private const string DeleteProfileSql = "delete from budget_profile where id = @id";
    private const string PaymentMethodIdsSql =
        "select pm.id from payment_methods pm join budget_to_profile_mapping btpm on btpm.id = pm.budget_person_id where btpm.budget_profile_id = @profileId";
    private const string DeletePaymentMethodsSql = "delete from payment_methods where id = any(@ids)";
    private const string SetPeriodSettingsSql = "update budget_profile set period_mode = @mode, period_close_day = @closeDay where id = @id returning " + ProfileCols;
    private const string PaydaysProfilesSql = "select id from budget_profile where period_mode = 'paydays'";

    // ── Income ──
    private const string IncomeSourcesSql = "select " + IncomeCols + " from income_source where budget_profile_id = @profileId order by id";
    private const string AddIncomeSourceSql =
        "insert into income_source (budget_profile_id, budget_person_id, name, income_type, default_amount, recurring, payment_frequency, before_tax, anchor_date, " +
        "early_arrival_tolerance_days, effective_from, effective_to, adjust_for_weekends, starts_period) " +
        "values (@budgetProfileId, @budgetPersonId, @name, @incomeType, @defaultAmount, @recurring, @paymentFrequency, @beforeTax, @anchorDate, " +
        "@earlyArrivalToleranceDays, @effectiveFrom, @effectiveTo, @adjustForWeekends, @startsPeriod) returning " + IncomeCols;
    private const string UpdatePeriodDatesSql = "update budget_period set start_date = @start, end_date = @end, end_confirmed = @endConfirmed where id = @id";
    private const string ClearStartsPeriodSql =
        "update income_source set starts_period = false where budget_profile_id = @profileId and budget_person_id = @personId and id <> @exceptSourceId and effective_to is null and starts_period";
    private const string UpdateIncomeSourceSql =
        "update income_source set name = @name, income_type = @incomeType, default_amount = @defaultAmount, recurring = @recurring, budget_person_id = @budgetPersonId, " +
        "payment_frequency = @paymentFrequency, before_tax = @beforeTax, anchor_date = @anchorDate, early_arrival_tolerance_days = @earlyArrivalToleranceDays, " +
        "adjust_for_weekends = @adjustForWeekends, starts_period = @startsPeriod where id = @id and budget_profile_id = @budgetProfileId returning " + IncomeCols;
    private const string DeleteIncomeSourceSql = "delete from income_source where id = @id and budget_profile_id = @profileId";
    private const string SetEffectiveToSql = "update income_source set effective_to = @effectiveTo where id = @id";
    private const string IncomeEntriesSql = "select " + EntryCols + " from income_entry where budget_period_id = @periodId order by id";
    private const string CreateIncomeEntrySql =
        "insert into income_entry (budget_period_id, income_source_id, budget_person_id, name, amount) " +
        "values (@budgetPeriodId, @incomeSourceId, @budgetPersonId, @name, @amount) returning " + EntryCols;
    private const string UpdateIncomeEntrySql = "update income_entry set amount = @amount where id = @id and budget_period_id = @periodId returning " + EntryCols;

    // ── Savings ──
    private const string SavingsByIdSql = "select " + SavingsCols + " from savings_source where id = @id and budget_profile_id = @profileId";
    private const string AddSavingsSql =
        "insert into savings_source (budget_profile_id, budget_person_id, name, amount, frequency, is_tax_reserve, federal_amount, state_amount, payment_method_id, payment_days) " +
        "values (@budgetProfileId, @budgetPersonId, @name, @amount, @frequency, @isTaxReserve, @federalAmount, @stateAmount, @paymentMethodId, @paymentDays) returning " + SavingsCols;
    private const string ListSavingsSql = "select " + SavingsCols + " from savings_source where budget_profile_id = @profileId order by id";
    private const string UpdateSavingsSql =
        "update savings_source set name = @name, amount = @amount, frequency = @frequency, budget_person_id = @budgetPersonId, payment_method_id = @paymentMethodId, " +
        "payment_days = @paymentDays where id = @id and budget_profile_id = @budgetProfileId returning " + SavingsCols;
    private const string DeleteSavingsSql = "delete from savings_source where id = @id and budget_profile_id = @profileId";
    // Targets the partial unique index (budget_profile_id, budget_person_id) WHERE is_tax_reserve.
    private const string UpsertTaxReserveSql =
        "insert into savings_source (budget_profile_id, budget_person_id, name, amount, frequency, is_tax_reserve, federal_amount, state_amount) " +
        "values (@profileId, @personId, 'Future Tax Payment', @amount, 'monthly', true, @federalAmount, @stateAmount) " +
        "on conflict (budget_profile_id, budget_person_id) where is_tax_reserve = true do update set " +
        "amount = excluded.amount, federal_amount = excluded.federal_amount, state_amount = excluded.state_amount returning " + SavingsCols;
    private const string DeleteTaxReserveSql = "delete from savings_source where budget_profile_id = @profileId and is_tax_reserve";
    private const string PaymentMethodPersonSql = "select budget_person_id from payment_methods where id = @paymentMethodId";
    private const string PaymentMethodExistsSql = "select exists (select 1 from payment_methods where id = @paymentMethodId)";

    // ── Period ──
    private const string CreatePeriodSql =
        "insert into budget_period (budget_profile_id, start_date, end_date, is_archived, end_confirmed) " +
        "values (@budgetProfileId, @startDate, @endDate, @isArchived, @endConfirmed) returning " + PeriodCols;
    private const string PeriodByIdSql = "select " + PeriodCols + " from budget_period where id = @id";
    private const string ListPeriodsSql = "select " + PeriodCols + " from budget_period where budget_profile_id = @profileId order by start_date desc";
    private const string LatestPeriodSql = "select " + PeriodCols + " from budget_period where budget_profile_id = @profileId order by start_date desc limit 1";
    private const string PeriodByDateSql =
        "select " + PeriodCols + " from budget_period where budget_profile_id = @profileId and start_date <= @date and end_date >= @date order by start_date desc limit 1";
    private const string ArchivePeriodSql = "update budget_period set is_archived = true where id = @id";
    private const string ExpiredProfilesSql =
        "select bp.budget_profile_id from budget_period bp where bp.end_date <= @cutoff and not exists " +
        "(select 1 from budget_period bp2 where bp2.budget_profile_id = bp.budget_profile_id and bp2.start_date > bp.start_date)";

    // ── People ──
    private const string ListPeopleSql = "select " + PersonCols + " from budget_to_profile_mapping where budget_profile_id = @profileId and is_active order by id";
    private const string PersonSql = "select " + PersonCols + " from budget_to_profile_mapping where id = @personId and budget_profile_id = @profileId";
    private const string CategoryUsableSql =
        "select exists (select 1 from category c where c.id = @categoryId and (c.user_id is null or c.user_id = @userId " +
        "or c.user_id = (select bp.user_id from budget_profile bp where bp.id = @budgetProfileId) " +
        "or c.user_id in (select m.user_id from budget_to_profile_mapping m where m.budget_profile_id = @budgetProfileId and m.user_id is not null) " +
        "or c.id in (select t.category_id from transaction t join budget_period p on t.budget_period_id = p.id where p.budget_profile_id = @budgetProfileId and t.category_id is not null) " +
        "or c.id in (select fe.category_id from fixed_expense fe where fe.budget_profile_id = @budgetProfileId and fe.category_id is not null)))";
    private const string PaymentMethodInBudgetSql =
        "select exists (select 1 from payment_methods pm join budget_to_profile_mapping m on m.id = pm.budget_person_id where pm.id = @paymentMethodId and m.budget_profile_id = @budgetProfileId)";
    private const string PersonByIdSql = "select " + PersonCols + " from budget_to_profile_mapping where id = @personId";
    private const string PersonByUserSql =
        "select " + PersonCols + " from budget_to_profile_mapping where budget_profile_id = @profileId and user_id = @userId and is_active limit 1";
    private const string PersonForUserExistsSql =
        "select exists (select 1 from budget_to_profile_mapping where budget_profile_id = @profileId and user_id = @userId and is_active)";
    private const string PersonNameExistsSql =
        "select exists (select 1 from budget_to_profile_mapping where budget_profile_id = @profileId and user_name = @userName and is_active)";
    private const string AddPersonSql =
        "insert into budget_to_profile_mapping (budget_profile_id, user_name, user_id, is_active, color, role, plan_chart_type, overview_chart_type, manual_match_review_enabled, focused_view_enabled) " +
        "values (@budgetProfileId, @userName, @userId, @isActive, @color, @role, @planChartType, @overviewChartType, @manualMatchReviewEnabled, @focusedViewEnabled) returning " + PersonCols;
    private const string PersonColorSql =
        "update budget_to_profile_mapping set color = @color where id = @personId and budget_profile_id = @profileId and is_active returning " + PersonCols;
    private const string PersonRoleSql =
        "update budget_to_profile_mapping set role = @role where id = @personId and budget_profile_id = @profileId and is_active returning " + PersonCols;
    private const string PersonPrefsSql =
        "update budget_to_profile_mapping set plan_chart_type = @planChartType, overview_chart_type = @overviewChartType " +
        "where budget_profile_id = @profileId and user_id = @userId and is_active returning " + PersonCols;
    private const string PersonMatchReviewSql =
        "update budget_to_profile_mapping set manual_match_review_enabled = @enabled where budget_profile_id = @profileId and user_id = @userId and is_active returning " + PersonCols;
    private const string PersonFocusedSql =
        "update budget_to_profile_mapping set focused_view_enabled = @enabled where budget_profile_id = @profileId and user_id = @userId and is_active returning " + PersonCols;
    private const string LinkPersonSql =
        "update budget_to_profile_mapping set user_id = @userId, role = @role where id = @personId and is_active and user_id is null returning " + PersonCols;
    private const string RemovePersonSql = "call soft_remove_person(@personId, @profileId)";
    private const string RemovePersonReassignSql =
        "call soft_remove_person_and_reassign(@personId, @profileId, @replacementPaymentMethodId, @replacementPersonId)";

    // ── Profile ──

    public async Task<List<BudgetProfile>> ListByUserIdAsync(Guid userId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<BudgetProfile>(ProfilesByUserSql, new { userId })).AsList();
    }

    public async Task<List<BudgetProfile>> ListByUserOrMemberAsync(Guid userId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<BudgetProfile>(ProfilesByUserOrMemberSql, new { userId })).AsList();
    }

    public async Task<BudgetProfile> GetByIdAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<BudgetProfile>(ProfileByIdSql, new { id }) ?? throw new NotFoundException("budget_profile", id.ToString());
    }

    public async Task<bool> ExistsByNameAndUserAsync(string name, Guid userId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.ExecuteScalarAsync<bool>(ProfileNameExistsSql, new { name, userId });
    }

    public async Task<BudgetProfile> CreateAsync(BudgetProfile p, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QuerySingleAsync<BudgetProfile>(CreateProfileSql, new
        {
            userId = p.UserId, name = p.Name, cycle = p.Cycle, countryCode = p.CountryCode, autoUpdatePlannedAmount = p.AutoUpdatePlannedAmount,
            periodMode = p.PeriodMode, periodCloseDay = p.PeriodCloseDay,
        });
    }

    public async Task<BudgetProfile> UpdateAsync(Guid id, string name, string cycle, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<BudgetProfile>(UpdateProfileSql, new { id, name, cycle }) ?? throw new NotFoundException("budget_profile", id.ToString());
    }

    public async Task<BudgetProfile> SetAutoUpdatePlannedAmountAsync(Guid id, bool enabled, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<BudgetProfile>(SetAutoUpdateSql, new { id, enabled }) ?? throw new NotFoundException("budget_profile", id.ToString());
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(DeleteProfileSql, new { id });
    }

    public async Task<List<Guid>> ListPaymentMethodIdsByBudgetProfileAsync(Guid profileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<Guid>(PaymentMethodIdsSql, new { profileId })).AsList();
    }

    public async Task DeletePaymentMethodsByIdsAsync(List<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return;
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(DeletePaymentMethodsSql, new { ids = ids.ToArray() });
    }

    public async Task<BudgetProfile> SetPeriodSettingsAsync(Guid id, string mode, int? closeDay, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<BudgetProfile>(SetPeriodSettingsSql, new { id, mode, closeDay }) ?? throw new NotFoundException("budget_profile", id.ToString());
    }

    // ── Income sources ──

    public async Task<List<IncomeSource>> ListIncomeSourcesAsync(Guid profileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<IncomeSource>(IncomeSourcesSql, new { profileId })).AsList();
    }

    public async Task<IncomeSource> AddIncomeSourceAsync(IncomeSource s, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QuerySingleAsync<IncomeSource>(AddIncomeSourceSql, new
        {
            budgetProfileId = s.BudgetProfileId, budgetPersonId = s.BudgetPersonId, name = s.Name, incomeType = s.IncomeType, defaultAmount = s.DefaultAmount,
            recurring = s.Recurring, paymentFrequency = s.PaymentFrequency, beforeTax = s.BeforeTax, anchorDate = s.AnchorDate,
            earlyArrivalToleranceDays = s.EarlyArrivalToleranceDays, effectiveFrom = s.EffectiveFrom, effectiveTo = s.EffectiveTo,
            adjustForWeekends = s.AdjustForWeekends, startsPeriod = s.StartsPeriod,
        });
    }

    public async Task UpdatePeriodDatesAsync(Guid id, DateOnly start, DateOnly end, bool endConfirmed, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(UpdatePeriodDatesSql, new { id, start, end, endConfirmed });
    }

    public async Task ClearStartsPeriodAsync(Guid profileId, int personId, int exceptSourceId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(ClearStartsPeriodSql, new { profileId, personId, exceptSourceId });
    }

    public async Task<IncomeSource> UpdateIncomeSourceAsync(IncomeSource s, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<IncomeSource>(UpdateIncomeSourceSql, new
        {
            id = s.Id, budgetProfileId = s.BudgetProfileId, name = s.Name, incomeType = s.IncomeType, defaultAmount = s.DefaultAmount, recurring = s.Recurring,
            budgetPersonId = s.BudgetPersonId, paymentFrequency = s.PaymentFrequency, beforeTax = s.BeforeTax, anchorDate = s.AnchorDate,
            earlyArrivalToleranceDays = s.EarlyArrivalToleranceDays, adjustForWeekends = s.AdjustForWeekends, startsPeriod = s.StartsPeriod,
        }) ?? throw new NotFoundException("income_source", s.Id.ToString());
    }

    public async Task DeleteIncomeSourceAsync(int id, Guid profileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(DeleteIncomeSourceSql, new { id, profileId });
    }

    public async Task SetIncomeSourceEffectiveToAsync(int id, DateOnly effectiveTo, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(SetEffectiveToSql, new { id, effectiveTo });
    }

    // ── Income entries ──

    public async Task<List<IncomeEntry>> ListIncomeEntriesAsync(Guid periodId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<IncomeEntry>(IncomeEntriesSql, new { periodId })).AsList();
    }

    public async Task<IncomeEntry> CreateIncomeEntryAsync(IncomeEntry e, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QuerySingleAsync<IncomeEntry>(CreateIncomeEntrySql, new
        {
            budgetPeriodId = e.BudgetPeriodId, incomeSourceId = e.IncomeSourceId, budgetPersonId = e.BudgetPersonId, name = e.Name, amount = e.Amount,
        });
    }

    public async Task<IncomeEntry> UpdateIncomeEntryAsync(int id, Guid periodId, decimal amount, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<IncomeEntry>(UpdateIncomeEntrySql, new { id, periodId, amount }) ?? throw new NotFoundException("income_entry", id.ToString());
    }

    // ── Savings sources ──

    public async Task<SavingsSource> GetSavingsSourceAsync(int id, Guid profileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<SavingsSource>(SavingsByIdSql, new { id, profileId }) ?? throw new NotFoundException("savings_source", id.ToString());
    }

    public async Task<SavingsSource> AddSavingsSourceAsync(SavingsSource s, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QuerySingleAsync<SavingsSource>(AddSavingsSql, new
        {
            budgetProfileId = s.BudgetProfileId, budgetPersonId = s.BudgetPersonId, name = s.Name, amount = s.Amount, frequency = s.Frequency,
            isTaxReserve = s.IsTaxReserve, federalAmount = s.FederalAmount, stateAmount = s.StateAmount, paymentMethodId = s.PaymentMethodId,
            paymentDays = s.PaymentDays,
        });
    }

    public async Task<List<SavingsSource>> ListSavingsSourcesAsync(Guid profileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<SavingsSource>(ListSavingsSql, new { profileId })).AsList();
    }

    public async Task<SavingsSource> UpdateSavingsSourceAsync(SavingsSource s, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<SavingsSource>(UpdateSavingsSql, new
        {
            id = s.Id, budgetProfileId = s.BudgetProfileId, name = s.Name, amount = s.Amount, frequency = s.Frequency, budgetPersonId = s.BudgetPersonId,
            paymentMethodId = s.PaymentMethodId, paymentDays = s.PaymentDays,
        }) ?? throw new NotFoundException("savings_source", s.Id.ToString());
    }

    public async Task DeleteSavingsSourceAsync(int id, Guid profileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(DeleteSavingsSql, new { id, profileId });
    }

    public async Task<SavingsSource> UpsertTaxReserveSavingsSourceAsync(
        Guid profileId, int personId, decimal amount, decimal federalAmount, decimal stateAmount, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QuerySingleAsync<SavingsSource>(UpsertTaxReserveSql, new { profileId, personId, amount, federalAmount, stateAmount });
    }

    public async Task DeleteTaxReserveSavingsSourceAsync(Guid profileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(DeleteTaxReserveSql, new { profileId });
    }

    public async Task<int?> GetPaymentMethodBudgetPersonIdAsync(Guid paymentMethodId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        if (!await conn.ExecuteScalarAsync<bool>(PaymentMethodExistsSql, new { paymentMethodId }))
        {
            throw new NotFoundException("payment_method", paymentMethodId.ToString());
        }
        return await conn.ExecuteScalarAsync<int?>(PaymentMethodPersonSql, new { paymentMethodId });
    }

    // ── Period ──

    public async Task<BudgetPeriod> CreatePeriodAsync(BudgetPeriod p, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QuerySingleAsync<BudgetPeriod>(CreatePeriodSql, new
        {
            budgetProfileId = p.BudgetProfileId, startDate = p.StartDate, endDate = p.EndDate, isArchived = p.IsArchived, endConfirmed = p.EndConfirmed,
        });
    }

    public async Task<BudgetPeriod> GetPeriodByIdAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<BudgetPeriod>(PeriodByIdSql, new { id }) ?? throw new NotFoundException("budget_period", id.ToString());
    }

    public async Task<List<BudgetPeriod>> ListPeriodsAsync(Guid profileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<BudgetPeriod>(ListPeriodsSql, new { profileId })).AsList();
    }

    public async Task<BudgetPeriod> GetLatestPeriodAsync(Guid profileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<BudgetPeriod>(LatestPeriodSql, new { profileId })
            ?? throw new NotFoundException("budget_period", "latest for " + profileId);
    }

    public async Task<BudgetPeriod?> GetPeriodByDateAsync(Guid profileId, DateOnly date, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<BudgetPeriod>(PeriodByDateSql, new { profileId, date });
    }

    public async Task ArchivePeriodAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(ArchivePeriodSql, new { id });
    }

    public async Task<List<Guid>> ListPaydaysProfileIdsAsync(CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<Guid>(PaydaysProfilesSql)).AsList();
    }

    public async Task<List<Guid>> ListProfileIdsWithExpiredPeriodAsync(DateOnly cutoff, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<Guid>(ExpiredProfilesSql, new { cutoff })).AsList();
    }

    // ── People ──

    public async Task<List<BudgetPerson>> ListPeopleAsync(Guid profileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<BudgetPerson>(ListPeopleSql, new { profileId })).AsList();
    }

    public async Task<BudgetPerson> GetPersonAsync(int personId, Guid profileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<BudgetPerson>(PersonSql, new { personId, profileId }) ?? throw new NotFoundException("budget_person", personId.ToString());
    }

    public async Task<bool> CategoryUsableInBudgetAsync(int categoryId, Guid budgetProfileId, Guid userId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QuerySingleAsync<bool>(CategoryUsableSql, new { categoryId, budgetProfileId, userId });
    }

    public async Task<bool> PaymentMethodInBudgetAsync(Guid paymentMethodId, Guid budgetProfileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QuerySingleAsync<bool>(PaymentMethodInBudgetSql, new { paymentMethodId, budgetProfileId });
    }

    public async Task<BudgetPerson> GetPersonByIdAsync(int personId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<BudgetPerson>(PersonByIdSql, new { personId }) ?? throw new NotFoundException("budget_person", personId.ToString());
    }

    public async Task<BudgetPerson> GetPersonByUserIdAsync(Guid profileId, Guid userId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<BudgetPerson>(PersonByUserSql, new { profileId, userId }) ?? throw new NotFoundException("budget_person", userId.ToString());
    }

    public async Task<bool> ExistsPersonForUserAsync(Guid profileId, Guid userId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.ExecuteScalarAsync<bool>(PersonForUserExistsSql, new { profileId, userId });
    }

    public async Task<bool> ExistsPersonAsync(Guid profileId, string userName, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.ExecuteScalarAsync<bool>(PersonNameExistsSql, new { profileId, userName });
    }

    public async Task<BudgetPerson> AddPersonAsync(BudgetPerson p, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QuerySingleAsync<BudgetPerson>(AddPersonSql, new
        {
            budgetProfileId = p.BudgetProfileId, userName = p.UserName, userId = p.UserId, isActive = p.IsActive, color = p.Color, role = p.Role,
            planChartType = p.PlanChartType, overviewChartType = p.OverviewChartType, manualMatchReviewEnabled = p.ManualMatchReviewEnabled,
            focusedViewEnabled = p.FocusedViewEnabled,
        });
    }

    public async Task<BudgetPerson> UpdatePersonColorAsync(int personId, Guid profileId, string color, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<BudgetPerson>(PersonColorSql, new { personId, profileId, color }) ?? throw new NotFoundException("budget_person", personId.ToString());
    }

    public async Task<BudgetPerson> UpdatePersonRoleAsync(int personId, Guid profileId, string role, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<BudgetPerson>(PersonRoleSql, new { personId, profileId, role }) ?? throw new NotFoundException("budget_person", personId.ToString());
    }

    public async Task<BudgetPerson> UpdatePersonPreferencesAsync(
        Guid profileId, Guid userId, string? planChartType, string? overviewChartType, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<BudgetPerson>(PersonPrefsSql, new { profileId, userId, planChartType, overviewChartType })
            ?? throw new NotFoundException("budget_person", userId.ToString());
    }

    public async Task<BudgetPerson> UpdatePersonManualMatchReviewPreferenceAsync(Guid profileId, Guid userId, bool enabled, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<BudgetPerson>(PersonMatchReviewSql, new { profileId, userId, enabled }) ?? throw new NotFoundException("budget_person", userId.ToString());
    }

    public async Task<BudgetPerson> UpdatePersonFocusedViewPreferenceAsync(Guid profileId, Guid userId, bool enabled, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<BudgetPerson>(PersonFocusedSql, new { profileId, userId, enabled }) ?? throw new NotFoundException("budget_person", userId.ToString());
    }

    // Only an active row that nobody is linked to yet; an already-linked one is NotFound.
    public async Task<BudgetPerson> LinkPersonToUserAsync(int personId, Guid userId, string role, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<BudgetPerson>(LinkPersonSql, new { personId, userId, role }) ?? throw new NotFoundException("budget_person", personId.ToString());
    }

    public async Task SoftRemovePersonAsync(int personId, Guid profileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(RemovePersonSql, new { personId, profileId });
    }

    public async Task SoftRemovePersonAndReassignAsync(
        int personId, Guid profileId, Guid replacementPaymentMethodId, int replacementPersonId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(RemovePersonReassignSql, new { personId, profileId, replacementPaymentMethodId, replacementPersonId });
    }
}
