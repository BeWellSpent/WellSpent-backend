using Dapper;
using Npgsql;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using WellSpent.Infrastructure.Persistence.Json;

namespace WellSpent.Infrastructure.Persistence;

public sealed class ChangelogRepository(NpgsqlDataSource dataSource) : IChangelogRepository
{
    private const string UniqueViolationSqlState = "23505";

    internal sealed class ReleaseRow
    {
        public Guid Id { get; set; }
        public string Component { get; set; } = "";
        public string Version { get; set; } = "";
        public DateTime ReleasedAt { get; set; }
        public Guid CreatedBy { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    internal sealed class ItemRow
    {
        public Guid Id { get; set; }
        public Guid ReleaseId { get; set; }
        public string ChangeType { get; set; } = "";
        public string SummaryJson { get; set; } = "{}";
        public int Position { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    private const string ReleaseColumns = "id as Id, component as Component, version as Version, released_at as ReleasedAt, created_by as CreatedBy, created_at as CreatedAt";
    private const string ItemColumns = "id as Id, release_id as ReleaseId, change_type as ChangeType, summary::text as SummaryJson, position as Position, created_at as CreatedAt";

    private const string ListReleasesSql = "select " + ReleaseColumns + " from changelog_release " +
        "where cardinality(@components) = 0 or component = any(@components) order by component, released_at desc, created_at desc";
    private const string ListItemsSql = "select " + ItemColumns + " from changelog_item where release_id = any(@ids) order by position, created_at";
    private const string InsertReleaseSql = "insert into changelog_release (component, version, released_at, created_by) " +
        "values (@component, @version, @releasedAt, @createdBy) returning " + ReleaseColumns;
    private const string InsertItemSql = "insert into changelog_item (release_id, change_type, summary, position) " +
        "values (@releaseId, @changeType, @summary::jsonb, @position) returning " + ItemColumns;

    public async Task<List<ChangelogRelease>> ListReleasesWithItemsAsync(IReadOnlyList<string> components, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var releaseRows = (await conn.QueryAsync<ReleaseRow>(ListReleasesSql, new { components = components.ToArray() })).AsList();

        var releases = releaseRows.Select(r => new ChangelogRelease
        {
            Id = r.Id, Component = r.Component, Version = r.Version, ReleasedAt = r.ReleasedAt, CreatedBy = r.CreatedBy, CreatedAt = r.CreatedAt,
        }).ToList();
        if (releases.Count == 0)
        {
            return releases;
        }

        var itemRows = await conn.QueryAsync<ItemRow>(ListItemsSql, new { ids = releases.Select(r => r.Id).ToArray() });
        var byRelease = releases.ToDictionary(r => r.Id);
        foreach (var item in itemRows)
        {
            byRelease[item.ReleaseId].Items.Add(new ChangelogItem
            {
                Id = item.Id, ReleaseId = item.ReleaseId, ChangeType = item.ChangeType,
                Summary = LocalizedTextJson.Read(item.SummaryJson), Position = item.Position, CreatedAt = item.CreatedAt,
            });
        }
        return releases;
    }

    public async Task<ChangelogRelease> CreateReleaseAsync(ChangelogRelease release, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            var row = await conn.QuerySingleAsync<ReleaseRow>(InsertReleaseSql, new
            {
                component = release.Component, version = release.Version, releasedAt = release.ReleasedAt, createdBy = release.CreatedBy,
            }, tx);
            release.Id = row.Id;
            release.CreatedAt = row.CreatedAt;

            foreach (var item in release.Items)
            {
                var saved = await conn.QuerySingleAsync<ItemRow>(InsertItemSql, new
                {
                    releaseId = row.Id, changeType = item.ChangeType, summary = LocalizedTextJson.Write(item.Summary), position = item.Position,
                }, tx);
                item.Id = saved.Id;
                item.ReleaseId = saved.ReleaseId;
                item.CreatedAt = saved.CreatedAt;
            }

            await tx.CommitAsync(ct);
        }
        catch (PostgresException ex) when (ex.SqlState == UniqueViolationSqlState)
        {
            // UNIQUE (component, version): republishing a version fails loudly rather than listing it twice.
            throw new DuplicateException("changelog_release", "version", $"{release.Component} {release.Version}");
        }
        return release;
    }
}
