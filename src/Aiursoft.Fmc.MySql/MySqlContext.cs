using System.Diagnostics.CodeAnalysis;
using Aiursoft.Fmc.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.Fmc.MySql;

[ExcludeFromCodeCoverage]

public class MySqlContext(DbContextOptions<MySqlContext> options) : TemplateDbContext(options);
