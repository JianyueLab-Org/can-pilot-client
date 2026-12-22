using CanClient.Core;

namespace CanClient.Tests;

public class AliasTests
{
    [Fact]
    public void ExpandsAliases()
    {
        var aliases = new Aliases();
        aliases.Parse("; 注释\r\n.brb .clear\r\n.hi $1 你好，$callsign $com2 $nope\r\n.two .hi $1 $2\r\n.loop .loop\r\n.grow .grow $1$1");
        string? Variable(string name) => name switch { "callsign" => "CCA1", "com2" => "", _ => null };
        Assert.Equal(5, aliases.Count);
        Assert.Equal(".clear", aliases.Expand(".BRB", Variable));
        Assert.Equal("ZSSS_TWR 你好，CCA1 ---- $nope 再见", aliases.Expand(".two ZSSS_TWR 再见", Variable));
        Assert.Throws<ArgumentException>(() => aliases.Expand(".loop", Variable));
        Assert.Throws<ArgumentException>(() => aliases.Expand(".grow xx", Variable));
    }

    [Fact]
    public void NestedExpansionKeepsBuiltInCommands()
    {
        var aliases = new Aliases(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".com1" });
        aliases.Parse(".tw .com1 118.100\n.COM1 unexpected text");
        Assert.False(aliases.Contains(".com1"));
        Assert.Equal(".com1 118.100", aliases.Expand(".tw", _ => null));
    }

    [Theory]
    [InlineData("$2", ".a A B C", "B C")]
    [InlineData("$1-$10", ".a 1 2 3 4 5 6 7 8 9 ten", "1-ten")]
    [InlineData("$1 $2", ".a $2 B", "$2 B")]
    [InlineData("x $1", ".a", "x")]
    [InlineData("$1２", ".a B", "B２")]
    [InlineData("$１", ".a B", "$１ B")]
    public void SubstitutesWholeArgumentNumbers(string replacement, string input, string expected)
    {
        var aliases = new Aliases();
        aliases.Parse(".a " + replacement);
        Assert.Equal(expected, aliases.Expand(input, _ => null));
    }

    [Fact]
    public void CreatesTemplateButKeepsUserFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "can-alias-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, "Aliases", "Alias.txt");
        try
        {
            var aliases = new Aliases();
            Assert.Null(aliases.Load(path));
            Assert.True(aliases.Contains(".tw"));
            File.WriteAllText(path, ".mine hello");
            Assert.Null(aliases.Load(path));
            Assert.Equal(1, aliases.Count);
            Assert.Equal(".mine hello", File.ReadAllText(path));
        }
        finally { Directory.Delete(root, true); }
    }
}
