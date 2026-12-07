using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.Core.Tests;

/// <summary>Port of <c>Tests/ZDMCPTermCoreTests/SessionTitleTests.swift</c>.</summary>
public sealed class SessionTitleTests
{
    [Fact]
    public void DefaultTitleAddsIndexFromSecondSession()
    {
        Assert.Equal("prod-api", LiveSessionSummary.DefaultTitle("prod-api", 1));
        Assert.Equal("prod-api #2", LiveSessionSummary.DefaultTitle("prod-api", 2));
    }

    [Fact]
    public void NormalizedCustomTitleCleansInputAndFallsBackToDefault()
    {
        const string defaultTitle = "prod-api #2";

        Assert.Equal("build box", LiveSessionSummary.NormalizedCustomTitle("  build box  ", defaultTitle));
        Assert.Equal("line1 line2 end", LiveSessionSummary.NormalizedCustomTitle("line1\nline2\tend", defaultTitle));

        // Blank input, null, and the default title all mean "use the default title".
        Assert.Null(LiveSessionSummary.NormalizedCustomTitle("", defaultTitle));
        Assert.Null(LiveSessionSummary.NormalizedCustomTitle("   \n ", defaultTitle));
        Assert.Null(LiveSessionSummary.NormalizedCustomTitle(null, defaultTitle));
        Assert.Null(LiveSessionSummary.NormalizedCustomTitle(" prod-api #2 ", defaultTitle));

        var tooLong = new string('a', LiveSessionSummary.MaxCustomTitleLength + 20);
        Assert.Equal(LiveSessionSummary.MaxCustomTitleLength, LiveSessionSummary.NormalizedCustomTitle(tooLong, defaultTitle)?.Length);
    }

    [Fact]
    public void SummaryTitlePrefersCustomTitle()
    {
        var plain = new LiveSessionSummary(Guid.NewGuid(), Guid.NewGuid(), 3, new TerminalSessionStatus.Running(), 80, 24, IsOpenInTab: true);
        Assert.Equal("db #3", plain.Title("db"));

        var renamed = plain with { CustomTitle = "migrations" };
        Assert.Equal("migrations", renamed.Title("db"));
    }
}
