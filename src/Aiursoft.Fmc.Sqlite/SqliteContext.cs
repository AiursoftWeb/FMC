using System.Diagnostics.CodeAnalysis;
using Aiursoft.Fmc.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.Fmc.Sqlite;

[ExcludeFromCodeCoverage]

public class SqliteContext(DbContextOptions<SqliteContext> options) : TemplateDbContext(options)
{
    public override Task<bool> CanConnectAsync()
    {
        return Task.FromResult(true);
    }
}
