using WellSpent.Infrastructure.Persistence;
using Xunit;

namespace WellSpent.Infrastructure.Tests.Persistence.Postgres;

[Collection(PostgresCollection.Name)]
public sealed class CountryRepositoryTests(PostgresFixture db)
{
    private readonly CountryRepository _repo = new(db.DataSource);

    [Fact]
    public async Task ListEnabled_ExcludesDisabled_AndOrdersByName()
    {
        await db.ExecuteAsync("delete from country_features; delete from countries");
        await db.ExecuteAsync("insert into countries (code, name, is_enabled) values ('ZB', 'Zebra Land', true), ('AA', 'Alpha Land', true), ('MM', 'Hidden Land', false)");

        var listed = await _repo.ListEnabledAsync(CancellationToken.None);

        Assert.Equal(["AA", "ZB"], listed.Select(c => c.Code));
        Assert.Equal("Alpha Land", listed[0].Name);
        Assert.All(listed, c => Assert.True(c.IsEnabled));
    }

    [Fact]
    public async Task ListFeatures_OrdersByCountryThenFeature()
    {
        await db.ExecuteAsync("delete from country_features; delete from countries");
        await db.ExecuteAsync("insert into countries (code, name) values ('AA', 'Alpha'), ('BB', 'Beta')");
        await db.ExecuteAsync("insert into country_features (country_code, feature_name, is_enabled) values ('BB', 'x', true), ('AA', 'b', false), ('AA', 'a', true)");

        var features = await _repo.ListFeaturesAsync(CancellationToken.None);

        Assert.Equal(["AA/a", "AA/b", "BB/x"], features.Select(f => $"{f.CountryCode}/{f.FeatureName}"));
        Assert.False(features[1].IsEnabled);
    }
}
