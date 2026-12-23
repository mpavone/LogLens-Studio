using LogLens.Core.Settings;

namespace LogLens.Core.Tests.Settings;

public sealed class FormattedViewSettingsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("loglens-fvs-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private string Write(string json)
    {
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, json);
        return path;
    }

    [Fact]
    public void Read_MissingFile_Defaults()
    {
        var s = FormattedViewSettings.Read(Path.Combine(_dir, "nope.json"));
        Assert.True(s.Enabled);
        Assert.Equal(2, s.Indent);
        Assert.Equal(0, s.MaxTempGiB);
    }

    [Fact]
    public void Read_Disabled()
    {
        var s = FormattedViewSettings.Read(Write("""{"fontSize":14,"formattedView":{"enabled":false,"indent":4,"maxTempGiB":1.5}}"""));
        Assert.False(s.Enabled);
        Assert.Equal(4, s.Indent);
        Assert.Equal(1.5, s.MaxTempGiB);
    }

    [Fact]
    public void Read_Indent4()
    {
        Assert.Equal(4, FormattedViewSettings.Read(Write("""{"FormattedView":{"Indent":4}}""")).Indent);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(0)]
    [InlineData(8)]
    public void Read_IndentOther_Is2(int indent)
    {
        Assert.Equal(2, FormattedViewSettings.Read(Write("{\"formattedView\":{\"indent\":" + indent + "}}")).Indent);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("")]
    [InlineData("[1,2]")]
    [InlineData("""{"formattedView":"x"}""")]
    [InlineData("""{"formattedView":{"enabled":"yes"}}""")]
    [InlineData("{}")]
    public void Read_InvalidJson_Defaults(string json)
    {
        var s = FormattedViewSettings.Read(Write(json));
        Assert.Equal(new FormattedViewSettings(), s);
    }

    [Fact]
    public void Read_UnreadablePath_Defaults()
    {
        Assert.Equal(new FormattedViewSettings(), FormattedViewSettings.Read(_dir));   // a directory
    }
}
