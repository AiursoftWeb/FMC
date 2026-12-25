using System.Diagnostics.CodeAnalysis;
using Aiursoft.FMC.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.FMC.MySql;

[ExcludeFromCodeCoverage]

public class MySqlContext(DbContextOptions<MySqlContext> options) : TemplateDbContext(options);
