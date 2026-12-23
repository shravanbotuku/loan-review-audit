namespace Audit;

// Where the database is and how to sign in. All values come from environment variables
// (see "Database" in the README). None of them is a secret except DATABASE_PASSWORD,
// which the platform never sets: it is only for local runs and CI against a plain PostgreSQL.
public sealed record DatabaseSettings(
    string Host,
    int Port,
    string Database,
    string User,
    string? Password,
    string? CaFile,
    string? Region)
{
    // Returns null when DATABASE_HOST is not set: the service then keeps events in memory.
    // Throws when DATABASE_HOST is set but the rest does not make a safe configuration.
    public static DatabaseSettings? FromEnvironment(Func<string, string?> get)
    {
        string? Value(string name) => string.IsNullOrWhiteSpace(get(name)) ? null : get(name);

        var host = Value("DATABASE_HOST");
        if (host is null) return null;

        var port = 5432;
        if (Value("DATABASE_PORT") is { } p && !int.TryParse(p, out port))
            throw new InvalidOperationException("DATABASE_PORT must be a number");

        var settings = new DatabaseSettings(
            host,
            port,
            Value("DATABASE_NAME") ?? throw new InvalidOperationException("DATABASE_NAME is required"),
            Value("DATABASE_USER") ?? throw new InvalidOperationException("DATABASE_USER is required"),
            Value("DATABASE_PASSWORD"),
            Value("DATABASE_CA_FILE"),
            Value("AWS_REGION"));

        // Without a password the service signs in with an IAM token, which needs the region.
        if (settings.Password is null && settings.Region is null)
            throw new InvalidOperationException("AWS_REGION is required to sign in with an IAM token");

        // Without a CA file the connection is not encrypted. That is only allowed with a password
        // (local run or CI), never with an IAM token, so a missing CA file cannot weaken a real deployment.
        if (settings.CaFile is null && settings.Password is null)
            throw new InvalidOperationException("DATABASE_CA_FILE is required when signing in with an IAM token");

        return settings;
    }

    public static DatabaseSettings? FromEnvironment() => FromEnvironment(Environment.GetEnvironmentVariable);
}
