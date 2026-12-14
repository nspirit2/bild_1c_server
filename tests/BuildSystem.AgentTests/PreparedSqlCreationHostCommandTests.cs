using BuildSystem.Agent;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace BuildSystem.AgentTests;

public sealed class PreparedSqlCreationHostCommandTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("missing")]
    [InlineData("unknown")]
    [InlineData("nested")]
    [InlineData("wrong-permit")]
    [InlineData("padded")]
    [InlineData("budget")]
    [InlineData("non-utc")]
    public void Prepared_permit_accepts_only_six_flat_pins(string mode)
    {
        var permit = Guid.NewGuid();
        var attempt = Guid.NewGuid();
        const string prefix = "Agent:PreparedSqlPermit:";
        var values = new Dictionary<string, string?>
        {
            [prefix + "PermitId"] = permit.ToString("D"),
            [prefix + "AttemptId"] = attempt.ToString("D"),
            [prefix + "RestoreIntentId"] = Guid.NewGuid().ToString("D"),
            [prefix + "ArtifactId"] = Guid.NewGuid().ToString("D"),
            [prefix + "IssuedAt"] = "2026-12-14T12:00:00.0000000+00:00",
            [prefix + "ReservedBytes"] = "33554432"
        };
        switch (mode)
        {
            case "missing": values.Remove(prefix + "ArtifactId"); break;
            case "unknown": values[prefix + "Other"] = "unexpected"; break;
            case "nested": values[prefix + "AttemptId:Override"] = "unexpected"; break;
            case "wrong-permit": permit = Guid.NewGuid(); break;
            case "padded": values[prefix + "AttemptId"] = " " + attempt.ToString("D"); break;
            case "budget": values[prefix + "ReservedBytes"] = "033554432"; break;
            case "non-utc": values[prefix + "IssuedAt"] = "2026-12-14T15:00:00.0000000+03:00"; break;
        }
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var options = new TargetCreationOneShotHostOptions { OperationId = Guid.NewGuid(), AgentId = Guid.NewGuid() };
        if (mode != "valid")
        {
            Assert.Throws<InvalidOperationException>(() => PreparedSqlCreationHostCommand.ReadPermit(permit, options, config));
            return;
        }
        var (binding, bytes) = PreparedSqlCreationHostCommand.ReadPermit(permit, options, config);
        Assert.Equal(permit, binding.PermitId);
        Assert.Equal(attempt, binding.AttemptId);
        Assert.Equal(TimeSpan.FromMinutes(5), binding.StartBefore - binding.IssuedAt);
        Assert.Equal(33554432L, bytes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1000000)]
    [InlineData(1200000)]
    [InlineData(1230000)]
    [InlineData(1234000)]
    [InlineData(1234500)]
    [InlineData(1234560)]
    [InlineData(1234567)]
    [InlineData(1)]
    public void Api_timestamp_preserves_every_tick(int ticks)
    {
        var instant = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero).AddTicks(ticks);
        var receipt = System.Text.Json.JsonSerializer.SerializeToElement(new { IssuedAt = instant },
            System.Text.Json.JsonSerializerOptions.Web);
        Assert.True(PreparedSqlCreationHostCommand.TryReadIssuedAt(receipt.GetProperty("issuedAt").GetString(), out var parsed));
        Assert.True(instant.EqualsExact(parsed));
    }

    [Theory]
    [InlineData("2026-12-14T12:00:00.12345678+00:00")]
    [InlineData("2026-12-14T12:00:00.+00:00")]
    [InlineData("2026-12-14T12:00:00Z")]
    [InlineData("2026-12-14T12:00:00-00:00")]
    [InlineData("2026-12-14T12:00:00")]
    public void Rejects_ambiguous_or_overprecise_issue_times(string text) =>
        Assert.False(PreparedSqlCreationHostCommand.TryReadIssuedAt(text, out _));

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
    [InlineData("true", null, "true")]
    [InlineData("true", "false", "true")]
    [InlineData("false", "true", "true")]
    [InlineData("true", "true", null)]
    [InlineData("true", "true", "false")]
    public async Task All_prepared_gates_are_required_before_opening_journal(string creation, string? mapping, string? owner)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agent:PreparedSqlCreation:Enabled"] = creation,
            ["Agent:PreparedSqlMappingEnabled"] = mapping,
            ["Agent:PreparedSqlDbOwnerConfirmed"] = owner,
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
