using System.Data;
using BuildSystem.Agent.Tools;
using Xunit;

namespace BuildSystem.AgentTests;

public sealed class SqlPreparedDatabaseReadbackTests
{
    private const string Machine = "SQLHOST";
    private const string Instance = "MSSQLSERVER";
    private static readonly RacInfobaseCreationScope Scope = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
    private static readonly SqlPreparedDatabaseCreationPlan Plan = SqlPreparedDatabaseCreationPlan.Create(Scope.ReservationId, 16 * 1024 * 1024);
    private static readonly SqlPreparedDatabaseBinding Binding = new(Scope, Plan.ReservedBytes);
    private static readonly Guid Marker = Guid.NewGuid();
    private static readonly SqlDatabaseRecoveryIdentity Recovery = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
    private static readonly DateTime Created = new(2026, 12, 8);

    private static DataTable Table(params Type[] types)
    {
        var result = new DataTable();
        foreach (var t in types) result.Columns.Add($"c{result.Columns.Count}", t);
        return result;
    }

    private static DataTable Header(bool textMarker = false)
    {
        var result = Table(typeof(string), typeof(string), typeof(string), typeof(int), typeof(DateTime),
            typeof(string), typeof(Guid), typeof(Guid), typeof(Guid), textMarker ? typeof(string) : typeof(Guid),
            typeof(string), typeof(bool), typeof(bool), typeof(bool), typeof(int));
        result.Rows.Add(Machine, Instance, Plan.DatabaseName, 7, Created, "ONLINE", Recovery.DatabaseGuid,
            Recovery.FamilyGuid, Recovery.RecoveryForkGuid, textMarker ? (object)Marker.ToString("D") : Marker,
            "Cyrillic_General_CI_AS", false, false, false, DBNull.Value);
        return result;
    }

    private static DataTable Files()
    {
        var result = Table(typeof(int), typeof(int), typeof(int), typeof(long), typeof(long), typeof(long), typeof(bool));
        result.Rows.Add(1, 0, 0, 1024L, 1024L, 1024L, false);
        result.Rows.Add(2, 1, 0, 1024L, 1024L, 1024L, false);
        return result;
    }

    [Fact]
    public async Task Valid_snapshot_returns_pinned_evidence_and_file_layout()
    {
        using var header = Header();
        using var files = Files();
        using var reader = new DataTableReader([header, files]);
        var readId = Guid.NewGuid();
        var result = await SqlPreparedDatabaseReadback.ParseAsync(reader, Binding, Plan, readId, Machine, Instance, default);
        Assert.Equal(Binding, result.Evidence.Binding);
        Assert.Equal(readId, result.Evidence.ReadId);
        Assert.Equal(Marker, result.Evidence.PreparationMarker);
        Assert.Equal(new SqlDatabaseObservedIdentity(Plan.DatabaseName, 7, Created, "ONLINE"), result.Evidence.Database);
        Assert.Equal(Recovery, result.Evidence.Recovery);
        Assert.Equal(new SqlPreparedDatabaseFile[] { new(1, 0, 0, 1024, 1024, 1024, false), new(2, 1, 0, 1024, 1024, 1024, false) }, result.Files);
    }

    [Theory]
    [InlineData("null-marker")]
    [InlineData("marker-type")]
    [InlineData("wrong-machine")]
    [InlineData("wrong-instance")]
    [InlineData("wrong-name")]
    [InlineData("offline")]
    [InlineData("wrong-collation")]
    [InlineData("read-only")]
    [InlineData("trustworthy")]
    [InlineData("chaining")]
    [InlineData("unknown-chaining")]
    [InlineData("snapshot")]
    [InlineData("empty-guid")]
    [InlineData("empty-header")]
    [InlineData("extra-header-row")]
    [InlineData("extra-column")]
    [InlineData("missing-column")]
    [InlineData("missing-file-set")]
    [InlineData("missing-file-row")]
    [InlineData("extra-file-row")]
    [InlineData("extra-empty-set")]
    public async Task Rejects_partial_inconsistent_or_ambiguous_snapshot(string fault)
    {
        using var header = Header(textMarker: fault == "marker-type");
        using var files = Files();
        using var extra = Files();
        extra.Rows.Clear();
        switch (fault)
        {
            case "null-marker": header.Rows[0][9] = DBNull.Value; break;
            case "wrong-machine": header.Rows[0][0] = "OTHER"; break;
            case "wrong-instance": header.Rows[0][1] = "OTHER"; break;
            case "wrong-name": header.Rows[0][2] = Plan.DatabaseName.ToUpperInvariant(); break;
            case "offline": header.Rows[0][5] = "OFFLINE"; break;
            case "wrong-collation": header.Rows[0][10] = "Latin1_General_CI_AS"; break;
            case "read-only": header.Rows[0][11] = true; break;
            case "trustworthy": header.Rows[0][12] = true; break;
            case "chaining": header.Rows[0][13] = true; break;
            case "unknown-chaining": header.Rows[0][13] = DBNull.Value; break;
            case "snapshot": header.Rows[0][14] = 8; break;
            case "empty-guid": header.Rows[0][8] = Guid.Empty; break;
            case "empty-header": header.Rows.Clear(); break;
            case "extra-header-row": header.Rows.Add(header.Rows[0].ItemArray); break;
            case "extra-column": header.Columns.Add("unexpected"); break;
            case "missing-column": header.Columns.RemoveAt(9); break;
            case "missing-file-row": files.Rows.RemoveAt(1); break;
            case "extra-file-row": files.Rows.Add(3, 0, 0, 1024L, 1024L, 1024L, false); break;
        }
        DataTable[] tables = fault switch { "missing-file-set" => [header], "extra-empty-set" => [header, files, extra], _ => [header, files] };
        using var reader = new DataTableReader(tables);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => SqlPreparedDatabaseReadback.ParseAsync(reader, Binding, Plan, Guid.NewGuid(), Machine, Instance, default));
    }

    [Theory]
    [InlineData("empty-read-id")]
    [InlineData("empty-attempt")]
    [InlineData("different-reservation")]
    [InlineData("different-budget")]
    public async Task Rejects_malformed_or_mismatched_caller_binding(string fault)
    {
        using var header = Header();
        using var files = Files();
        using var reader = new DataTableReader([header, files]);
        var binding = fault switch
        {
            "empty-attempt" => Binding with { Scope = Scope with { AttemptId = Guid.Empty } },
            "different-reservation" => Binding with { Scope = Scope with { ReservationId = Guid.NewGuid() } },
            "different-budget" => Binding with { ReservedBytes = Plan.ReservedBytes + 1 },
            _ => Binding
        };
        var readId = fault == "empty-read-id" ? Guid.Empty : Guid.NewGuid();
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => SqlPreparedDatabaseReadback.ParseAsync(reader, binding, Plan, readId, Machine, Instance, default));
    }
}
