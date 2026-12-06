using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace StratoTrace.Data;

/// <summary>Lets `dotnet ef` build the context without the application host.</summary>
public sealed class StratoTraceDbContextFactory : IDesignTimeDbContextFactory<StratoTraceDbContext>
{
    public StratoTraceDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<StratoTraceDbContext>()
            .UseSqlite($"Data Source={StratoTraceDbContext.DefaultDatabasePath}")
            .Options;

        return new StratoTraceDbContext(options);
    }
}
