using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace OneBiz.Platform.Data;

/// <summary>
/// Used only by <c>dotnet ef</c> to build the model when generating migrations. No database connection is opened.
/// </summary>
internal sealed class DesignTimePlatformDbContextFactory : IDesignTimeDbContextFactory<PlatformDbContext>
{
    public PlatformDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<PlatformDbContext>();
        options.UsePlatformDb("Host=localhost;Database=platformdb_design");
        return new PlatformDbContext(options.Options);
    }
}
