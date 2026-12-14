namespace BuildSystem.Agent;

// A trusted name pin prevents accidental use of another credential. It is not a rights check.
internal sealed class PreparedSqlLoginPin
{
    private readonly string expected;
    private PreparedSqlLoginPin(string name) => expected = name;

    internal static PreparedSqlLoginPin FromConfiguration(string? name)
    {
        if (name is not { Length: >= 1 and <= 128 } || !char.IsAsciiLetter(name[0]) ||
            name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') ||
            name.Equals("sa", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("ci", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("PreparedSqlLoginUnavailable");
        return new(name);
    }

    internal void DemandMatch(string? delivered)
    {
        if (!string.Equals(expected, delivered, StringComparison.Ordinal))
            throw new InvalidOperationException("PreparedSqlLoginUnavailable");
    }

    public override string ToString() => "PreparedSqlLoginPin [details omitted]";
}
