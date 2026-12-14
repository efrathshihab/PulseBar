using PulseBar.Services.Cleaner;
using Xunit;

namespace PulseBar.Tests.Cleaner;

/// <summary>The .obsolete parser accepts only plain folder names marked true.</summary>
public class ObsoleteExtensionsTests
{
    [Theory]
    [InlineData(@"..\..\Documents")]
    [InlineData(@"..")]
    [InlineData(@"a..b")]
    [InlineData(@"sub\folder")]
    [InlineData(@"sub/folder")]
    [InlineData(@"\absolute")]
    [InlineData(@"/absolute")]
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:evil")]
    [InlineData(@"name:stream")]
    [InlineData(@"wild*")]
    [InlineData(@".")]
    [InlineData(@"trailing.")]
    [InlineData(@"trailing ")]
    [InlineData(@" leading")]
    [InlineData(@"")]
    [InlineData(@"   ")]
    public void UnsafeNames_AreRejected(string name)
    {
        Assert.False(ObsoleteExtensions.IsPlainFolderName(name));

        string json = $$"""{{{System.Text.Json.JsonSerializer.Serialize(name)}}: true}""";
        Assert.Empty(ObsoleteExtensions.Parse(json));
    }

    [Fact]
    public void Parse_KeepsOnlyTrueEntriesWithPlainNames()
    {
        const string json = """
            {
              "ms-python.python-2024.1.0": true,
              "esbenp.prettier-vscode-10.0.0": false,
              "..\\..\\.ssh": true,
              "a/b": true,
              "github.copilot-1.2.3": "true",
              "rust-lang.rust-analyzer-0.3.1-win32-x64": true
            }
            """;

        var names = ObsoleteExtensions.Parse(json);

        Assert.Equal(new[] { "ms-python.python-2024.1.0", "rust-lang.rust-analyzer-0.3.1-win32-x64" }, names);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[\"a\"]")]
    [InlineData("true")]
    [InlineData("{\"a\": true")]
    public void Malformed_YieldsNothing(string json)
    {
        Assert.Empty(ObsoleteExtensions.Parse(json));
    }
}
