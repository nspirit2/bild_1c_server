using System.Data;
using BuildSystem.Agent.Tools;
using Xunit;

namespace BuildSystem.AgentTests;

public sealed class SqlPreparedDatabaseFileReaderTests
{
    private static readonly SqlPreparedDatabaseCreationPlan Plan =
        SqlPreparedDatabaseCreationPlan.Create(Guid.NewGuid(), 16 * 1024 * 1024);

    private static DataTable Inventory(Type? maxType = null)
    {
        var table = new DataTable();
        foreach (var type in new[] { typeof(int), typeof(int), typeof(int), typeof(long), maxType ?? typeof(long), typeof(long), typeof(bool) })
            table.Columns.Add(new DataColumn($"c{table.Columns.Count}", type));
        table.Rows.Add(1, 0, 0, 1024L, 1024L, 1024L, false);
        table.Rows.Add(2, 1, 0, 1024L, 1024L, 1024L, false);
        return table;
    }

    [Fact]
    public async Task Reads_exact_catalog_and_preserves_a_read_only_snapshot()
    {
        using var table = Inventory();
        using var reader = table.CreateDataReader();
        var result = await SqlPreparedDatabaseFileReader.ReadAsync(reader, Plan, default);
        Assert.Equal(new SqlPreparedDatabaseFile[] { new(1, 0, 0, 1024, 1024, 1024, false), new(2, 1, 0, 1024, 1024, 1024, false) }, result);
        Assert.True(Assert.IsAssignableFrom<IList<SqlPreparedDatabaseFile>>(result).IsReadOnly);
    }

    [Theory]
    [InlineData("missing-row")]
    [InlineData("extra-row")]
    [InlineData("extra-result")]
    [InlineData("wrong-type")]
    [InlineData("extra-column")]
    [InlineData("null")]
    [InlineData("unbounded")]
    public async Task Rejects_incomplete_ambiguous_or_unbounded_catalog(string fault)
    {
        using var table = Inventory(fault == "wrong-type" ? typeof(int) : null);
        using var extra = Inventory();
        switch (fault)
        {
            case "missing-row": table.Rows.RemoveAt(1); break;
            case "extra-row": table.Rows.Add(3, 0, 0, 1024L, 1024L, 1024L, false); break;
            case "extra-column": table.Columns.Add("unexpected"); break;
            case "null": table.Rows[1][4] = DBNull.Value; break;
            case "unbounded": table.Rows[1][4] = -1L; break;
        }
        using var reader = new DataTableReader(fault == "extra-result" ? [table, extra] : [table]);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SqlPreparedDatabaseFileReader.ReadAsync(reader, Plan, default));
        Assert.Equal("PreparedDatabaseFileCatalogMismatch", error.Message);
    }

    [Fact]
    public async Task Cancelled_read_does_not_consume_rows()
    {
        using var table = Inventory();
        using var reader = table.CreateDataReader();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SqlPreparedDatabaseFileReader.ReadAsync(reader, Plan, new CancellationToken(true)));
        Assert.True(reader.Read());
        Assert.Equal(1, reader.GetInt32(0));
    }
}
