using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using LarisVMS.Core.Entities;
using LarisVMS.Infrastructure.Data;
using LarisVMS.Infrastructure.Services;

namespace LarisVMS.Tests;

/// <summary>A stored setting that isn't a valid value still reads as the caller's default, but now
/// says so in the log: a broken security switch reading as "off" shouldn't go unnoticed. The value
/// itself isn't logged (it could be anything an admin typed).</summary>
public class SettingsResolverWarningTests
{
    [Fact]
    public async Task AMalformedValue_ReturnsTheDefault_AndLogsAWarningNamingTheKey()
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        // A key no other test uses: SettingsResolver's cache is shared by the whole process.
        var key = "Test.Malformed." + Guid.NewGuid().ToString("N");
        db.Settings.Add(new Setting { Id = Guid.NewGuid(), Key = key, Value = "not-a-bool-secret" });
        await db.SaveChangesAsync();
        var logger = new ListLogger();
        var settings = new SettingsResolver(db, logger);

        var value = await settings.GetAsync(key, true);

        Assert.True(value);
        var warning = Assert.Single(logger.Messages);
        Assert.Contains(key, warning);
        Assert.DoesNotContain("not-a-bool-secret", warning);
    }

    private sealed class ListLogger : ILogger<SettingsResolver>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Messages.Add(formatter(state, exception));
        }
    }
}
