using BuildSystem.Agent;
using BuildSystem.Agent.Execution;
using Xunit;

namespace BuildSystem.AgentTests;

public sealed class PreparedRacReadbackTests
{
    [Theory]
    [InlineData("match")]
    [InlineData("empty")]
    [InlineData("wrong-name")]
    [InlineData("split")]
    [InlineData("stale")]
    [InlineData("missing-id")]
    public void Requires_ack_and_exact_name_on_same_record_in_fresh_inventory(string mode)
    {
        var reservation = Guid.NewGuid();
        var name = $"bs_test_{reservation:N}";
        var id = Guid.NewGuid();
        var scope = new InfobaseInventoryReadbackScope(Guid.NewGuid(), 1, Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), reservation, Guid.NewGuid(), name);
        var text = mode switch
        {
            "empty" => "",
            "wrong-name" => $"infobase : {id:D}\nname : another",
            "split" => $"infobase : {id:D}\nname : another\n\ninfobase : {Guid.NewGuid():D}\nname : {name}",
            _ => $"infobase : {id:D}\nname : {name}"
        };
        var result = InfobaseInventoryReadback.Parse(scope, 0, false, text);
        void Verify() => PreparedSqlTrustedObservers.DemandExactRegistration(
            mode == "stale" ? scope with { ObservationId = Guid.NewGuid() } : scope,
            result, mode == "missing-id" ? Guid.Empty : id);
        if (mode == "match") Verify();
        else Assert.Throws<TargetCreationTrustedAdapterException>(Verify);
    }
}
