using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Mcop.Infrastructure;

public sealed class McopDesignTimeDbContextFactory : IDesignTimeDbContextFactory<McopDbContext>
{
    public McopDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<McopDbContext>()
            .UseNpgsql("Host=localhost;Database=mcop;Username=mcop")
            .Options;
        return new McopDbContext(options);
    }
}
