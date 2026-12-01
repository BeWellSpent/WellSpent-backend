using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace WellSpent.Infrastructure.Persistence;

/// <summary>
/// Lets <c>dotnet ef dbcontext optimize</c> build the context without running the API. It never connects: generating
/// the compiled model only reads the model, so this connection string is a placeholder. See <c>make ef-model</c>.
/// </summary>
internal sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<WellSpentDbContext>
{
    public WellSpentDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<WellSpentDbContext>()
            .UseNpgsql("Host=localhost;Database=design_time_only")
            .Options);
}
