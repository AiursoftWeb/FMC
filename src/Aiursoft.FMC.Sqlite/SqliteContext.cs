using System.Diagnostics.CodeAnalysis;
using Aiursoft.FMC.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.FMC.Sqlite;

[ExcludeFromCodeCoverage]

public class SqliteContext(DbContextOptions<SqliteContext> options) : TemplateDbContext(options)
{
    public override Task<bool> CanConnectAsync()
    {
        return Task.FromResult(true);
    }
}
