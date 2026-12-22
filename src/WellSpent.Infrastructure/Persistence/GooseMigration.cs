namespace WellSpent.Infrastructure.Persistence;

/// <summary>Each goose file holds an "Up" and a "Down" section; only Up is a runnable script.</summary>
public static class GooseMigration
{
    public static string ExtractUpSection(string sql)
    {
        const string upMarker = "-- +goose Up";
        const string downMarker = "-- +goose Down";

        var upIndex = sql.IndexOf(upMarker, StringComparison.Ordinal);
        var start = upIndex >= 0 ? upIndex + upMarker.Length : 0;

        var downIndex = sql.IndexOf(downMarker, start, StringComparison.Ordinal);
        var end = downIndex >= 0 ? downIndex : sql.Length;

        return sql[start..end];
    }
}
