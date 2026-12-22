using Dapper;
using Npgsql;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Infrastructure.Persistence;

public sealed class InviteRepository(NpgsqlDataSource dataSource) : IInviteRepository
{
    private const string CreateSql =
        "insert into budget_invite (budget_profile_id, email, role, status, invited_by, budget_person_id, expires_at) " +
        "values (@budgetProfileId, @email, @role, @status, @invitedBy, @budgetPersonId, @expiresAt) returning " + SqlColumns.BudgetInvite;
    private const string ByTokenSql = "select " + SqlColumns.BudgetInvite + " from budget_invite where token = @token";
    private const string ByIdSql = "select " + SqlColumns.BudgetInvite + " from budget_invite where id = @id";
    private const string ByProfileSql = "select " + SqlColumns.BudgetInvite + " from budget_invite where budget_profile_id = @profileId order by created_at desc";
    private const string CountByInviterSql = "select count(*)::int from budget_invite where invited_by = @invitedBy and created_at >= @since";
    private const string CountByProfileSql = "select count(*)::int from budget_invite where budget_profile_id = @budgetProfileId and created_at >= @since";
    private const string UpdateStatusSql = "update budget_invite set status = @status where id = @id returning " + SqlColumns.BudgetInvite;

    public async Task<BudgetInvite> CreateAsync(BudgetInvite invite, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QuerySingleAsync<BudgetInvite>(CreateSql, new
        {
            budgetProfileId = invite.BudgetProfileId, email = invite.Email, role = invite.Role, status = invite.Status,
            invitedBy = invite.InvitedBy, budgetPersonId = invite.BudgetPersonId, expiresAt = invite.ExpiresAt,
        });
    }

    public async Task<BudgetInvite> GetByTokenAsync(Guid token, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<BudgetInvite>(ByTokenSql, new { token })
            ?? throw new NotFoundException("invite", token.ToString());
    }

    public async Task<BudgetInvite> GetByIdAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<BudgetInvite>(ByIdSql, new { id })
            ?? throw new NotFoundException("invite", id.ToString());
    }

    public async Task<List<BudgetInvite>> ListByProfileAsync(Guid profileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<BudgetInvite>(ByProfileSql, new { profileId })).AsList();
    }

    public async Task<BudgetInvite> UpdateStatusAsync(Guid id, string status, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<BudgetInvite>(UpdateStatusSql, new { id, status })
            ?? throw new NotFoundException("invite", id.ToString());
    }

    public async Task<int> CountByInviterSinceAsync(Guid invitedBy, DateTime since, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QuerySingleAsync<int>(CountByInviterSql, new { invitedBy, since });
    }

    public async Task<int> CountByProfileSinceAsync(Guid budgetProfileId, DateTime since, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QuerySingleAsync<int>(CountByProfileSql, new { budgetProfileId, since });
    }
}
