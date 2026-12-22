using Dapper;
using Npgsql;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using WellSpent.Infrastructure.Persistence.Json;

namespace WellSpent.Infrastructure.Persistence;

public sealed class StatusBannerRepository(NpgsqlDataSource dataSource) : IStatusBannerRepository
{
    private const string Columns =
        "id as Id, severity as Severity, message::text as MessageJson, starts_at as StartsAt, ends_at as EndsAt, created_by as CreatedBy, created_at as CreatedAt";

    // The Message column is jsonb; read it as text and parse with the source-generated context.
    internal sealed class BannerRow
    {
        public Guid Id { get; set; }
        public string Severity { get; set; } = "";
        public string MessageJson { get; set; } = "{}";
        public DateTime StartsAt { get; set; }
        public DateTime EndsAt { get; set; }
        public Guid CreatedBy { get; set; }
        public DateTime CreatedAt { get; set; }

        public StatusBanner ToEntity() => new()
        {
            Id = Id, Severity = Severity, Message = LocalizedTextJson.Read(MessageJson),
            StartsAt = StartsAt, EndsAt = EndsAt, CreatedBy = CreatedBy, CreatedAt = CreatedAt,
        };
    }

    // At most one banner is shown: highest severity, then most recently created (same ordering the Go SQL used).
    private const string ActiveSql = "select " + Columns + " from status_banner where starts_at <= now() and ends_at > now() " +
        "order by case severity when 'critical' then 3 when 'warning' then 2 else 1 end desc, created_at desc limit 1";
    private const string CreateSql = "insert into status_banner (severity, message, starts_at, ends_at, created_by) " +
        "values (@severity, @message::jsonb, @startsAt, @endsAt, @createdBy) returning " + Columns;
    private const string ListSql = "select " + Columns + " from status_banner order by created_at desc limit @limit";
    // live -> ends_at = now, scheduled -> ends_at = starts_at (never shows), expired -> unchanged; one atomic statement.
    private const string ExpireSql = "update status_banner set ends_at = least(ends_at, greatest(starts_at, now())) where id = @id returning " + Columns;

    public async Task<StatusBanner> GetActiveAsync(CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var row = await conn.QueryFirstOrDefaultAsync<BannerRow>(ActiveSql);
        return row?.ToEntity() ?? throw new NotFoundException("status_banner", "active");
    }

    public async Task<StatusBanner> CreateAsync(StatusBanner banner, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var row = await conn.QuerySingleAsync<BannerRow>(CreateSql, new
        {
            severity = banner.Severity,
            message = LocalizedTextJson.Write(banner.Message),
            startsAt = banner.StartsAt,
            endsAt = banner.EndsAt,
            createdBy = banner.CreatedBy,
        });
        return row.ToEntity();
    }

    public async Task<List<StatusBanner>> ListAsync(int limit, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync<BannerRow>(ListSql, new { limit });
        return rows.Select(r => r.ToEntity()).ToList();
    }

    public async Task<StatusBanner> ExpireAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var row = await conn.QueryFirstOrDefaultAsync<BannerRow>(ExpireSql, new { id });
        return row?.ToEntity() ?? throw new NotFoundException("status_banner", id.ToString());
    }
}
