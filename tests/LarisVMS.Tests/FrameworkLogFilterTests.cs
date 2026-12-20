using LarisVMS.Core.Logging;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LarisVMS.Tests;

public class FrameworkLogFilterTests
{
    [Fact]
    public void ForFileLogger_LetsAppDebugThrough_AndHidesFrameworkNoiseUntilDebug()
    {
        var provider = new FileLoggerProvider(Path.GetTempPath(), "test", LogLevel.Information);
        var filter = FrameworkLogFilter.ForFileLogger(provider, "Microsoft.AspNetCore");

        // The app's own Debug lines reach the file logger, which keeps them only at Debug.
        Assert.True(filter("Faces[Front Door]", LogLevel.Debug));
        // Framework chatter stays hidden at Information, warnings always pass.
        Assert.False(filter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Information));
        Assert.True(filter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning));

        provider.MinLevel = LogLevel.Debug;
        Assert.True(filter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Information));
    }

    [Fact]
    public void FileLogger_AtDebug_IsEnabledForDebugThroughTheLoggingFramework()
    {
        var provider = new FileLoggerProvider(Path.GetTempPath(), "test", LogLevel.Debug);
        using var factory = LoggerFactory.Create(b =>
        {
            b.AddProvider(provider);
            b.AddFilter<FileLoggerProvider>(FrameworkLogFilter.ForFileLogger(provider, "Microsoft.AspNetCore"));
        });
        var logger = factory.CreateLogger("Faces[Front Door]");
        Assert.True(logger.IsEnabled(LogLevel.Debug));

        provider.MinLevel = LogLevel.Information;
        Assert.False(logger.IsEnabled(LogLevel.Debug));
    }
}
