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
