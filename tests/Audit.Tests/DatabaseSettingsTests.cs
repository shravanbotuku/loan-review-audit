using Audit;
using Xunit;

namespace Audit.Tests;

// No database needed: these only check how the environment variables are read.
public class DatabaseSettingsTests
{
    private static DatabaseSettings? Read(params (string, string)[] vars)
    {
        var env = vars.ToDictionary(v => v.Item1, v => v.Item2);
        return DatabaseSettings.FromEnvironment(name => env.GetValueOrDefault(name));
    }

    [Fact]
    public void NoHost_MeansMemory() =>
        Assert.Null(Read(("DATABASE_USER", "audit")));

    [Fact]
    public void IamSignIn_NeedsCaFileAndRegion()
    {
        var s = Read(("DATABASE_HOST", "db.example.com"), ("DATABASE_NAME", "loan_review"), ("DATABASE_USER", "audit"),
                     ("DATABASE_CA_FILE", "/certs/bundle.pem"), ("AWS_REGION", "us-east-1"));
        Assert.NotNull(s);
        Assert.Null(s!.Password);
        Assert.Equal(5432, s.Port);
    }

    [Fact]
    public void IamSignIn_WithoutCaFile_IsRefused() =>
        Assert.Throws<InvalidOperationException>(() =>
            Read(("DATABASE_HOST", "db.example.com"), ("DATABASE_NAME", "loan_review"), ("DATABASE_USER", "audit"),
                 ("AWS_REGION", "us-east-1")));

    [Fact]
    public void IamSignIn_WithoutRegion_IsRefused() =>
        Assert.Throws<InvalidOperationException>(() =>
            Read(("DATABASE_HOST", "db.example.com"), ("DATABASE_NAME", "loan_review"), ("DATABASE_USER", "audit"),
                 ("DATABASE_CA_FILE", "/certs/bundle.pem")));

    [Fact]
    public void Password_NeedsNeitherCaFileNorRegion() =>
        Assert.NotNull(Read(("DATABASE_HOST", "localhost"), ("DATABASE_NAME", "loan_review"), ("DATABASE_USER", "audit"),
                            ("DATABASE_PASSWORD", "local-only")));

    [Fact]
    public void BadPort_IsRefused() =>
        Assert.Throws<InvalidOperationException>(() =>
            Read(("DATABASE_HOST", "localhost"), ("DATABASE_PORT", "abc"), ("DATABASE_NAME", "x"), ("DATABASE_USER", "y"),
                 ("DATABASE_PASSWORD", "z")));
}
