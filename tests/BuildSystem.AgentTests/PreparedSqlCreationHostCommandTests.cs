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
