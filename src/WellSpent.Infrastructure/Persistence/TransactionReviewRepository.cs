using Dapper;
using Npgsql;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Infrastructure.Persistence;

public sealed class TransactionReviewRepository(NpgsqlDataSource dataSource) : ITransactionReviewRepository
{
    private const string Cols = SqlColumns.TransactionReview;
    private const string UpsertSql =
        "insert into transaction_review (budget_period_id, transaction_id, matched_transaction_id, match_score, status) " +
        "values (@budgetPeriodId, @transactionId, @matchedTransactionId, @score, 'pending') " +
        "on conflict (transaction_id) do update set matched_transaction_id = excluded.matched_transaction_id, match_score = excluded.match_score, status = 'pending' " +
        "returning " + Cols;
    // Every period's reviews: closed periods are editable, so their pending matches are actionable (#120).
    private const string ListSql =
        "select tr.id as Id, tr.budget_period_id as BudgetPeriodId, tr.transaction_id as TransactionId, tr.matched_transaction_id as MatchedTransactionId, " +
        "tr.match_score as MatchScore, tr.status as Status, tr.created_at as CreatedAt, t.name as TransactionName, t.amount as TransactionAmount, " +
        "mt.name as MatchedTransactionName, pm.budget_person_id as TransactionPersonId, mpm.budget_person_id as MatchedTransactionPersonId, " +
        "t.date as TransactionDate, coalesce(pm.alias, pm.name) as TransactionPaymentMethodName, (t.plaid_transaction_id is not null) as TransactionImported, " +
        "mt.planned_amount as MatchedTransactionPlannedAmount " +
        "from transaction_review tr join transaction t on t.id = tr.transaction_id join transaction mt on mt.id = tr.matched_transaction_id " +
        "join budget_period bp on bp.id = tr.budget_period_id left join payment_methods pm on pm.id = t.payment_method_id " +
        "left join payment_methods mpm on mpm.id = mt.payment_method_id " +
        "where bp.budget_profile_id = @budgetProfileId and tr.status <> 'dismissed' order by tr.match_score desc";
    private const string ByIdSql = "select " + Cols + " from transaction_review where id = @id";
    private const string UpdateStatusSql = "update transaction_review set status = @status where id = @id";
    private const string ByTransactionSql = "select " + Cols + " from transaction_review where transaction_id = @transactionId";
    private const string ByMatchedSql = "select " + Cols + " from transaction_review where matched_transaction_id = @matchedTransactionId";
    private const string DeleteIfPendingSql = "delete from transaction_review where id = @id and status = 'pending'";
    private const string UpdateScoreSql = "update transaction_review set match_score = @score where id = @id and status = 'pending'";
    private const string DismissConfirmedSql =
        "update transaction_review set status = 'dismissed' where matched_transaction_id = @matchedTransactionId and status = 'confirmed'";
    private const string CreateAliasSql =
        "insert into fixed_expense_alias (fixed_expense_id, alias) values (@fixedExpenseId, @alias) on conflict (fixed_expense_id, alias) do nothing";
    private const string DeleteAliasSql = "delete from fixed_expense_alias where fixed_expense_id = @fixedExpenseId and alias = @alias";
    private const string ListAliasesSql = "select alias from fixed_expense_alias where fixed_expense_id = @fixedExpenseId";

    internal sealed class ListRow
    {
        public Guid Id { get; set; }
        public Guid BudgetPeriodId { get; set; }
        public Guid TransactionId { get; set; }
        public Guid MatchedTransactionId { get; set; }
        public decimal MatchScore { get; set; }
        public string Status { get; set; } = "";
        public DateTime CreatedAt { get; set; }
        public string? TransactionName { get; set; }
        public decimal TransactionAmount { get; set; }
        public string? MatchedTransactionName { get; set; }
        public int? TransactionPersonId { get; set; }
        public int? MatchedTransactionPersonId { get; set; }
        public DateOnly? TransactionDate { get; set; }
        public string? TransactionPaymentMethodName { get; set; }
        public bool TransactionImported { get; set; }
        public decimal MatchedTransactionPlannedAmount { get; set; }
    }

    public async Task<TransactionReview> UpsertAsync(Guid budgetPeriodId, Guid transactionId, Guid matchedTransactionId, decimal score, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QuerySingleAsync<TransactionReview>(UpsertSql, new { budgetPeriodId, transactionId, matchedTransactionId, score });
    }

    public async Task<List<TransactionReviewListRow>> ListAsync(Guid budgetProfileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync<ListRow>(ListSql, new { budgetProfileId });
        return rows.Select(r => new TransactionReviewListRow(
            r.Id, r.BudgetPeriodId, r.TransactionId, r.MatchedTransactionId, r.MatchScore, r.Status, r.CreatedAt,
            r.TransactionName, r.TransactionAmount, r.MatchedTransactionName, r.TransactionPersonId, r.MatchedTransactionPersonId,
            r.TransactionDate, r.TransactionPaymentMethodName, r.TransactionImported, r.MatchedTransactionPlannedAmount)).ToList();
    }

    public async Task<TransactionReview> GetByIdAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<TransactionReview>(ByIdSql, new { id }) ?? throw new NotFoundException("transaction_review", id.ToString());
    }

    public async Task UpdateStatusAsync(Guid id, string status, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(UpdateStatusSql, new { id, status });
    }

    public async Task<TransactionReview?> GetByTransactionIdAsync(Guid transactionId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<TransactionReview>(ByTransactionSql, new { transactionId });
    }

    public async Task<List<TransactionReview>> ListByMatchedTransactionIdAsync(Guid matchedTransactionId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<TransactionReview>(ByMatchedSql, new { matchedTransactionId })).AsList();
    }

    public async Task DeleteIfPendingAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(DeleteIfPendingSql, new { id });
    }

    public async Task UpdateScoreIfPendingAsync(Guid id, decimal score, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(UpdateScoreSql, new { id, score });
    }

    public async Task DismissConfirmedByMatchedTransactionAsync(Guid matchedTransactionId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(DismissConfirmedSql, new { matchedTransactionId });
    }

    public async Task CreateAliasAsync(Guid fixedExpenseId, string alias, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(CreateAliasSql, new { fixedExpenseId, alias });
    }

    public async Task DeleteAliasAsync(Guid fixedExpenseId, string alias, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(DeleteAliasSql, new { fixedExpenseId, alias });
    }

    public async Task<List<string>> ListAliasesAsync(Guid fixedExpenseId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<string>(ListAliasesSql, new { fixedExpenseId })).AsList();
    }
}
