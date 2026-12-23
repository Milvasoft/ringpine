using LogServer.Access;

namespace Server.Tests;

public class ScopeTests
{
    private static Scope S(params (string Project, string[] Services)[] l) => new([.. l.Select(x => new Limit(x.Project, x.Services))]);

    [Fact]
    public void Allows_only_what_is_listed()
    {
        var s = S(("shop", ["checkout", "web*"]), ("bank", []));
        Assert.True(s.Allows("shop", "checkout"));
        Assert.True(s.Allows("shop", "web-1"));
        Assert.True(s.Allows("bank", "anything"));
        Assert.False(s.Allows("shop", "admin"));
        Assert.False(s.Allows("", "checkout"));
        Assert.True(Scope.All.Allows("", "x"));
        Assert.False(S().Allows("shop", "checkout"));
    }

    [Fact]
    public void Within_never_widens()
    {
        Assert.False(S(("shop", [])).Within("bank").Allows("bank", "x"));
        Assert.True(S(("*", ["web"])).Within("bank").Allows("bank", "web"));
        Assert.False(S(("*", ["web"])).Within("bank").Allows("shop", "web"));
        Assert.False(S(("*", ["web"])).Within("bank").Allows("bank", "api"));
        Assert.False(Scope.All.Within("bank").Allows("shop", "x"));
    }

    [Fact]
    public void Covers_is_strict()
    {
        Assert.True(Scope.All.Covers(Scope.All));
        Assert.False(S(("*", [])).Covers(Scope.All));
        Assert.True(S(("*", [])).Covers(S(("shop", ["a"]))));
        Assert.True(S(("shop", ["web*"])).Covers(S(("shop", ["web-*"]))));
        Assert.False(S(("shop", ["web-1"])).Covers(S(("shop", ["web*"]))));
        Assert.False(S(("shop", ["web"])).Covers(S(("shop", []))));
        Assert.False(S(("shop", [])).Covers(S(("*", ["web"]))));
        Assert.True(S(("shop", [])).Covers(S()));
    }

    [Fact]
    public void Sql_uses_parameters_only()
    {
        var a = new Dictionary<string, object>();
        var sql = S(("shop' OR 1=1 --", ["a'b", "web*"])).Sql(a);
        Assert.DoesNotContain("'", sql);
        Assert.Equal(3, a.Count);
        Assert.Equal("1", Scope.All.Sql(a));
        Assert.Equal("0", S().Sql(a));
    }

    [Fact]
    public void Permission_scope_is_the_union_of_the_roles_that_give_it()
    {
        var a = new Actor("u", "u", new HashSet<string> { Perm.Logs, Perm.Alerts }, null, [new(new HashSet<string> { Perm.Logs }, null), new(new HashSet<string> { Perm.Alerts, Perm.Logs }, [new("shop", [])])]);
        Assert.Null(a.Scope(Perm.Logs).Limits);
        Assert.False(a.Scope(Perm.Alerts).Allows("bank", "x"));
        Assert.False(a.Scope(Perm.Keys).Allows("shop", "x"));
    }
}
