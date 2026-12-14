using BuildSystem.Agent;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace BuildSystem.AgentTests;

public sealed class PreparedSqlCreationHostCommandTests
{
    [Fact]
    public void Only_exact_prepared_command_and_nonempty_permit_are_accepted()
    {
        var id = Guid.NewGuid();
        const string command = "run-prepared-sql-creation-once";
        Assert.True(PreparedSqlCreationHostCommand.TryParse([command, id.ToString("D")], out var parsed));
        Assert.Equal(id, parsed);
        foreach (var args in new string[][] { [], [command], [command, id.ToString("N")],
            [command, Guid.Empty.ToString("D")], [command, id.ToString("D"), "--force"],
            ["run-target-creation-once", id.ToString("D")] })
            Assert.False(PreparedSqlCreationHostCommand.TryParse(args, out _));
    }

    [Fact]
    public void Prepared_login_requires_a_separate_exact_redacted_pin()
    {
        const string expected = "test_registration_01";
        var pin = PreparedSqlLoginPin.FromConfiguration(expected);
        pin.DemandMatch(expected);
        Assert.DoesNotContain(expected, pin.ToString());
        foreach (var invalid in new string?[] { null, "", "CI", "sa", "Sa", "ci", " user", "user ", "x\ny", new string('x', 129) })
            Assert.Equal("PreparedSqlLoginUnavailable", Assert.Throws<InvalidOperationException>(
                () => PreparedSqlLoginPin.FromConfiguration(invalid)).Message);
        foreach (var other in new string?[] { null, "", "ci", "sa", "another_login", expected.ToUpperInvariant(), expected + " " })
            Assert.Equal("PreparedSqlLoginUnavailable", Assert.Throws<InvalidOperationException>(
                () => pin.DemandMatch(other)).Message);
    }

    [Theory]
    [InlineData("true", null)]
    [InlineData("true", "false")]
    [InlineData("false", "true")]
    public async Task Both_prepared_gates_are_required_before_opening_journal(string creation, string? mapping)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agent:PreparedSqlCreation:Enabled"] = creation,
            ["Agent:PreparedSqlMappingEnabled"] = mapping,
        }).Build();
        using var output = new StringWriter();
        Assert.Equal(3, await PreparedSqlCreationHostCommand.RunAsync(Guid.NewGuid(), config, output, new(true)));
        Assert.Contains("PreparedSqlCreationDisabled", output.ToString());
    }

    [Fact]
    public async Task Legacy_enable_does_not_enable_prepared_command_even_with_cancellation()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agent:TargetCreationOneShot:Enabled"] = "true",
            ["Agent:PreparedSqlPermit:IssuedAt"] = "invalid",
            ["Agent:DataDirectory"] = "invalid"
        }).Build();
        using var output = new StringWriter();
        Assert.Equal(3, await PreparedSqlCreationHostCommand.RunAsync(Guid.NewGuid(), config, output, new(true)));
        Assert.Contains("PreparedSqlCreationDisabled", output.ToString());
        Assert.DoesNotContain("invalid", output.ToString());
    }
}
