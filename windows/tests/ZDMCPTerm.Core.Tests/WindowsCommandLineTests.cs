using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.Core.Tests;

public class WindowsCommandLineTests
{
    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("", "\"\"")]
    [InlineData("two words", "\"two words\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData(@"C:\Program Files\", "\"C:\\Program Files\\\\\"")]
    [InlineData(@"C:\dir\file", @"C:\dir\file")]
    [InlineData("a\\\"b", "\"a\\\\\\\"b\"")]
    [InlineData("tab\there", "\"tab\there\"")]
    public void QuotesArgumentsTheWayCommandLineToArgvSplitsThem(string argument, string expected)
    {
        Assert.Equal(expected, WindowsCommandLine.QuoteArgument(argument));
    }

    [Fact]
    public void BuildsAProgramWithArguments()
    {
        var line = WindowsCommandLine.Build(@"C:\Program Files\PowerShell\7\pwsh.exe", ["-NoLogo", "-Command", "Write-Output 'a b'"]);
        Assert.Equal("\"C:\\Program Files\\PowerShell\\7\\pwsh.exe\" -NoLogo -Command \"Write-Output 'a b'\"", line);
    }

    [Fact]
    public void EnvironmentBlockIsSortedCaseInsensitivelyAndDoubleTerminated()
    {
        var block = WindowsCommandLine.BuildEnvironmentBlock(
            [new("Path", @"C:\Windows"), new("b", "2"), new("A", "1"), new("REMOVE", "x")],
            [new("TERM", "xterm-256color"), new("path", @"C:\bin"), new("remove", null)]);
        Assert.Equal("A=1\0b=2\0Path=C:\\bin\0TERM=xterm-256color\0\0", block);
    }

    [Fact]
    public void EmptyEnvironmentBlockStillHasTwoTerminators()
    {
        Assert.Equal("\0\0", WindowsCommandLine.BuildEnvironmentBlock([], []));
    }

    [Theory]
    [InlineData("")]
    [InlineData("A=B")]
    public void RejectsInvalidVariableNames(string name)
    {
        Assert.Throws<ArgumentException>(() => WindowsCommandLine.BuildEnvironmentBlock([], [new(name, "x")]));
    }
}
