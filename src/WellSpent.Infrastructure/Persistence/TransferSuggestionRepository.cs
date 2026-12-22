using Dapper;
using Npgsql;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Infrastructure.Persistence;

public sealed class TransferSuggestionRepository(NpgsqlDataSource dataSource) : ITransferSuggestionRepository
{
    private const string UnsuggestedSql =
        "select " + SqlColumns.Transaction + " from transaction t where flow = 'transfer' and not is_excluded and date is not null " +
        "and exists (select 1 from budget_period p where p.id = t.budget_period_id and p.budget_profile_id = @budgetProfileId) " +
        "and not exists (select 1 from transfer_suggestion_transaction i where i.transaction_id = t.id)";
    private const string CreateSql = "select create_transfer_suggestions(@budgetProfileId, @kinds, @directions, @descriptions, @itemSuggestion, @itemTransaction)";
    private const string PendingSql =
        "select " + SqlColumns.TransferSuggestion + " from transfer_suggestion where budget_profile_id = @budgetProfileId and status = 'pending' order by created_at desc";
    private const string ByIdSql = "select " + SqlColumns.TransferSuggestion + " from transfer_suggestion where id = @id";
    private const string ItemsSql = "select suggestion_id as SuggestionId, transaction_id as TransactionId from transfer_suggestion_transaction where suggestion_id = any(@ids)";
    private const string TransactionsSql = "select " + SqlColumns.Transaction + " from transaction where id = any(@ids)";
    private const string ResolveSql =
        "update transfer_suggestion set status = 'resolved', resolution = @resolution, resolved_at = now(), resolved_by = @resolvedBy where id = @id";

    public async Task<List<Transaction>> ListUnsuggestedTransfersAsync(Guid budgetProfileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<Transaction>(UnsuggestedSql, new { budgetProfileId })).AsList();
    }

    public async Task CreateAsync(IEnumerable<TransferSuggestion> suggestions, CancellationToken ct)
    {
        var list = suggestions.ToList();
        if (list.Count == 0)
        {
            return;
        }
        var itemSuggestion = new List<int>();
        var itemTransaction = new List<Guid>();
        for (var i = 0; i < list.Count; i++)
        {
            foreach (var item in list[i].Items)
            {
                itemSuggestion.Add(i + 1);
                itemTransaction.Add(item.TransactionId);
            }
        }
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var ids = (await conn.QueryAsync<Guid>(CreateSql, new
        {
            budgetProfileId = list[0].BudgetProfileId,
            kinds = list.Select(s => s.Kind).ToArray(),
            directions = list.Select(s => s.Direction).ToArray(),
            descriptions = list.Select(s => s.Description).ToArray(),
            itemSuggestion = itemSuggestion.ToArray(),
            itemTransaction = itemTransaction.ToArray(),
        })).AsList();
        for (var i = 0; i < list.Count; i++)
        {
            list[i].Id = ids[i];
        }
    }

    public async Task<List<TransferSuggestion>> ListPendingAsync(Guid budgetProfileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var list = (await conn.QueryAsync<TransferSuggestionRow>(PendingSql, new { budgetProfileId })).Select(r => r.ToEntity()).ToList();
        await AttachItemsAsync(conn, list);
        return list;
    }

    public async Task<TransferSuggestion> GetAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var suggestion = (await conn.QueryFirstOrDefaultAsync<TransferSuggestionRow>(ByIdSql, new { id }))?.ToEntity()
            ?? throw new NotFoundException("transfer_suggestion", id.ToString());
        await AttachItemsAsync(conn, [suggestion]);
        return suggestion;
    }

    public async Task<List<Transaction>> ListTransactionsAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<Transaction>(TransactionsSql, new { ids = ids.ToArray() })).AsList();
    }

    public async Task MarkResolvedAsync(Guid id, string resolution, Guid resolvedBy, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(ResolveSql, new { id, resolution, resolvedBy });
    }

    private static async Task AttachItemsAsync(NpgsqlConnection conn, List<TransferSuggestion> suggestions)
    {
        if (suggestions.Count == 0)
        {
            return;
        }
        var items = await conn.QueryAsync<TransferSuggestionTransaction>(ItemsSql, new { ids = suggestions.Select(s => s.Id).ToArray() });
        var byId = suggestions.ToDictionary(s => s.Id);
        foreach (var item in items)
        {
            byId[item.SuggestionId].Items.Add(item);
        }
    }
}
