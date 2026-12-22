using WellSpent.Infrastructure.Persistence;
using Xunit;

namespace WellSpent.Infrastructure.Tests.Persistence.Postgres;

[Collection(PostgresCollection.Name)]
public sealed class AppVersionPolicyRepositoryTests(PostgresFixture db)
{
    private readonly AppVersionPolicyRepository _repo = new(db.DataSource);

    [Fact]
    public async Task Find_NoRow_ReturnsNull()
    {
        await db.ExecuteAsync("delete from app_version_policy");

        Assert.Null(await _repo.FindAsync("ios", CancellationToken.None));
    }

    [Fact]
    public async Task Find_ReturnsThePlatformsPolicy_AndNotAnotherPlatforms()
    {
        await db.ExecuteAsync("delete from app_version_policy");
        await db.ExecuteAsync("insert into app_version_policy (platform, minimum_build, update_url) values ('ios', 154, 'https://apps.apple.com/app/x')");

        var policy = await _repo.FindAsync("ios", CancellationToken.None);

        Assert.NotNull(policy);
        Assert.Equal("ios", policy.Platform);
        Assert.Equal(154, policy.MinimumBuild);
        Assert.Equal("https://apps.apple.com/app/x", policy.UpdateUrl);
        Assert.Null(await _repo.FindAsync("android", CancellationToken.None));
    }
}
