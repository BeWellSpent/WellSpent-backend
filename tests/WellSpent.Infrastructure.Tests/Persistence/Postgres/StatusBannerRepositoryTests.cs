using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using WellSpent.Infrastructure.Persistence;
using Xunit;

namespace WellSpent.Infrastructure.Tests.Persistence.Postgres;

[Collection(PostgresCollection.Name)]
public sealed class StatusBannerRepositoryTests(PostgresFixture db)
{
    private readonly StatusBannerRepository _repo = new(db.DataSource);

    private StatusBanner Banner(string severity, TimeSpan startsIn, TimeSpan endsIn, string en = "hello") => new()
    {
        Severity = severity,
        Message = new() { ["en"] = en, ["es"] = "hola" },
        StartsAt = DateTime.UtcNow + startsIn,
        EndsAt = DateTime.UtcNow + endsIn,
        CreatedBy = db.UserId,
    };

    [Fact]
    public async Task GetActive_NothingLive_ThrowsNotFound()
    {
        await db.ExecuteAsync("truncate status_banner");
        await _repo.CreateAsync(Banner("info", TimeSpan.FromHours(1), TimeSpan.FromHours(2)), CancellationToken.None);

        await Assert.ThrowsAsync<NotFoundException>(() => _repo.GetActiveAsync(CancellationToken.None));
    }

    [Fact]
    public async Task GetActive_PicksHighestSeverity_ThenNewest()
    {
        await db.ExecuteAsync("truncate status_banner");
        await _repo.CreateAsync(Banner("info", -TimeSpan.FromHours(1), TimeSpan.FromHours(1), "info"), CancellationToken.None);
        await _repo.CreateAsync(Banner("critical", -TimeSpan.FromHours(1), TimeSpan.FromHours(1), "old critical"), CancellationToken.None);
        await _repo.CreateAsync(Banner("critical", -TimeSpan.FromHours(1), TimeSpan.FromHours(1), "new critical"), CancellationToken.None);
        await _repo.CreateAsync(Banner("warning", -TimeSpan.FromHours(1), TimeSpan.FromHours(1), "warning"), CancellationToken.None);

        var active = await _repo.GetActiveAsync(CancellationToken.None);

        Assert.Equal("new critical", active.Message["en"]);
        Assert.Equal("critical", active.Severity);
    }

    [Fact]
    public async Task Create_RoundTripsLocalizedMessageAndGeneratedColumns()
    {
        await db.ExecuteAsync("truncate status_banner");

        var created = await _repo.CreateAsync(Banner("warning", -TimeSpan.FromMinutes(1), TimeSpan.FromHours(1)), CancellationToken.None);

        Assert.NotEqual(Guid.Empty, created.Id);
        Assert.NotEqual(default, created.CreatedAt);
        Assert.Equal(db.UserId, created.CreatedBy);
        Assert.Equal("hola", created.Message["es"]);
        var listed = Assert.Single(await _repo.ListAsync(10, CancellationToken.None));
        Assert.Equal(created.Id, listed.Id);
        Assert.Equal("hello", listed.Message["en"]);
    }

    [Fact]
    public async Task List_NewestFirst_AndHonoursLimit()
    {
        await db.ExecuteAsync("truncate status_banner");
        await _repo.CreateAsync(Banner("info", -TimeSpan.FromHours(1), TimeSpan.FromHours(1), "first"), CancellationToken.None);
        await Task.Delay(20);
        await _repo.CreateAsync(Banner("info", -TimeSpan.FromHours(1), TimeSpan.FromHours(1), "second"), CancellationToken.None);

        var listed = await _repo.ListAsync(1, CancellationToken.None);

        Assert.Equal("second", Assert.Single(listed).Message["en"]);
    }

    [Fact]
    public async Task Expire_LiveBanner_EndsNow()
    {
        await db.ExecuteAsync("truncate status_banner");
        var live = await _repo.CreateAsync(Banner("info", -TimeSpan.FromHours(1), TimeSpan.FromHours(1)), CancellationToken.None);

        var expired = await _repo.ExpireAsync(live.Id, CancellationToken.None);

        Assert.True(expired.EndsAt <= DateTime.UtcNow.AddSeconds(1));
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.GetActiveAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Expire_ScheduledBanner_CollapsesToEmptyWindow()
    {
        await db.ExecuteAsync("truncate status_banner");
        var scheduled = await _repo.CreateAsync(Banner("info", TimeSpan.FromHours(1), TimeSpan.FromHours(2)), CancellationToken.None);

        var expired = await _repo.ExpireAsync(scheduled.Id, CancellationToken.None);

        Assert.Equal(scheduled.StartsAt, expired.EndsAt);
    }

    [Fact]
    public async Task Expire_AlreadyExpired_IsUnchanged()
    {
        await db.ExecuteAsync("truncate status_banner");
        var past = await _repo.CreateAsync(Banner("info", -TimeSpan.FromHours(2), -TimeSpan.FromHours(1)), CancellationToken.None);

        var expired = await _repo.ExpireAsync(past.Id, CancellationToken.None);

        Assert.Equal(past.EndsAt, expired.EndsAt);
    }

    [Fact]
    public async Task Expire_UnknownId_ThrowsNotFound() =>
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.ExpireAsync(Guid.NewGuid(), CancellationToken.None));
}
