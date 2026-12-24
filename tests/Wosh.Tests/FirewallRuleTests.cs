using Wosh.Windows;
using Xunit;

namespace Wosh.Tests;

public class FirewallRuleTests
{
    private const string Program = @"C:\Tools\mosh-server.exe";
    private const string RuleName = "mosh-server";
    private const string UdpField = "|Protocol=17";
    private const string TcpField = "|Protocol=6";
    private const string PrivateField = "|Profile=Private";
    private const string PublicField = "|Profile=Public";
    private const string AnyProtocol = "";
    private const string AnyProfile = "";

    [Theory]
    [InlineData(UdpField, PrivateField, true)]
    [InlineData(UdpField, AnyProfile, true)]
    [InlineData(UdpField, PublicField + PrivateField, true)]
    [InlineData(AnyProtocol, PrivateField, true)]
    [InlineData(TcpField, PrivateField, false)]
    [InlineData(UdpField, PublicField, false)]
    public void Covers_udp_on_private_networks(string protocol, string profile, bool covers) =>
        Assert.Equal(covers, FirewallRule.Parse(RuleText(protocol: protocol, profile: profile)).Covers(Program));

    [Fact]
    public void A_program_path_matches_in_any_case() =>
        Assert.True(FirewallRule.Parse(RuleText(program: Program.ToUpperInvariant())).Covers(Program));

    [Fact]
    public void Another_program_is_not_covered()
    {
        const string otherProgram = @"C:\Tools\other.exe";
        Assert.False(FirewallRule.Parse(RuleText(program: otherProgram)).Covers(Program));
    }

    [Fact]
    public void A_rule_that_is_off_covers_nothing()
    {
        const string off = "FALSE";
        Assert.False(FirewallRule.Parse(RuleText(active: off)).Covers(Program));
    }

    [Fact]
    public void An_outbound_rule_covers_nothing()
    {
        const string outbound = "Out";
        Assert.False(FirewallRule.Parse(RuleText(direction: outbound)).Covers(Program));
    }

    [Fact]
    public void Tells_block_from_allow_and_reads_the_name()
    {
        const string block = "Block";
        var allowing = FirewallRule.Parse(RuleText());
        var blocking = FirewallRule.Parse(RuleText(action: block));

        Assert.True(allowing.Allows && !allowing.Blocks);
        Assert.True(blocking.Blocks && !blocking.Allows);
        Assert.Equal(RuleName, blocking.Name);
    }

    private static string RuleText(
        string action = "Allow",
        string active = "TRUE",
        string direction = "In",
        string protocol = UdpField,
        string profile = PrivateField,
        string program = Program) =>
        $"v2.33|Action={action}|Active={active}|Dir={direction}{protocol}{profile}|LPort2_10=60000-61000|App={program}|Name={RuleName}|";
}
