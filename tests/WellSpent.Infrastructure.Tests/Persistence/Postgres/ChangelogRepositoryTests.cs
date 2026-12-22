using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using WellSpent.Infrastructure.Persistence;
using Xunit;

namespace WellSpent.Infrastructure.Tests.Persistence.Postgres;

[Collection(PostgresCollection.Name)]
public sealed class ChangelogRepositoryTests(PostgresFixture db)
{
    private readonly ChangelogRepository _repo = new(db.DataSource);

    private ChangelogRelease Release(string component, string version, params string[] itemsEn) => new()
    {
        Component = component,
        Version = version,
        ReleasedAt = DateTime.UtcNow,
        CreatedBy = db.UserId,
        Items = itemsEn.Select((en, i) => new ChangelogItem
        {
            ChangeType = "added",
            Summary = new() { ["en"] = en, ["es"] = en + " (es)" },
            Position = i,
        }).ToList(),
    };

    [Fact]
    public async Task Create_ThenList_RoundTripsReleaseWithItemsInPositionOrder()
    {
        await db.ExecuteAsync("truncate changelog_release cascade");

        var created = await _repo.CreateReleaseAsync(Release("server", "2.0.0", "first", "second", "third"), CancellationToken.None);

        Assert.NotEqual(Guid.Empty, created.Id);
        Assert.All(created.Items, i => Assert.Equal(created.Id, i.ReleaseId));
        var listed = Assert.Single(await _repo.ListReleasesWithItemsAsync([], CancellationToken.None));
        Assert.Equal("2.0.0", listed.Version);
        Assert.Equal(["first", "second", "third"], listed.Items.Select(i => i.Summary["en"]));
        Assert.Equal("first (es)", listed.Items[0].Summary["es"]);
        Assert.Equal("added", listed.Items[0].ChangeType);
    }

    [Fact]
    public async Task List_FiltersByComponent_AndOrdersNewestFirstWithinOne()
    {
        await db.ExecuteAsync("truncate changelog_release cascade");
        await _repo.CreateReleaseAsync(Release("ios", "1.0.0", "a"), CancellationToken.None);
        await _repo.CreateReleaseAsync(Release("server", "2.0.0", "b"), CancellationToken.None);
        await db.ExecuteAsync("update changelog_release set released_at = now() - interval '1 day' where version = '2.0.0'");
        await _repo.CreateReleaseAsync(Release("server", "2.1.0", "c"), CancellationToken.None);

        var serverOnly = await _repo.ListReleasesWithItemsAsync(["server"], CancellationToken.None);
        var all = await _repo.ListReleasesWithItemsAsync([], CancellationToken.None);

        Assert.Equal(["2.1.0", "2.0.0"], serverOnly.Select(r => r.Version));
        Assert.Equal(3, all.Count);
        Assert.Equal("ios", all[0].Component);
    }

    [Fact]
    public async Task List_NoReleases_ReturnsEmpty()
    {
        await db.ExecuteAsync("truncate changelog_release cascade");

        Assert.Empty(await _repo.ListReleasesWithItemsAsync(["web"], CancellationToken.None));
    }

    [Fact]
    public async Task Create_SameComponentAndVersionTwice_ThrowsDuplicate_AndKeepsOneRelease()
    {
        await db.ExecuteAsync("truncate changelog_release cascade");
        await _repo.CreateReleaseAsync(Release("web", "1.0.0", "a"), CancellationToken.None);

        await Assert.ThrowsAsync<DuplicateException>(() => _repo.CreateReleaseAsync(Release("web", "1.0.0", "b"), CancellationToken.None));

        var listed = Assert.Single(await _repo.ListReleasesWithItemsAsync([], CancellationToken.None));
        Assert.Equal("a", Assert.Single(listed.Items).Summary["en"]);
    }
}
