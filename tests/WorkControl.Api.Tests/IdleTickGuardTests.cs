using System.Text.Json;
using Microsoft.Data.Sqlite;
using WorkControl.Agent;
using Xunit;

namespace WorkControl.Api.Tests;

public sealed class IdleTickGuardTests
{
    [Theory]
    [InlineData("io")]
    [InlineData("permission")]
    [InlineData("security")]
    [InlineData("crypto")]
    [InlineData("json")]
    [InlineData("sqlite")]
    public void Profile_or_queue_failure_is_reported_and_next_tick_can_run(string kind)
    {
        Exception error = kind switch
        {
            "io" => new IOException("synthetic"),
            "permission" => new UnauthorizedAccessException("synthetic"),
            "security" => new System.Security.SecurityException("synthetic"),
            "crypto" => new System.Security.Cryptography.CryptographicException("synthetic"),
            "json" => new JsonException("synthetic"),
            _ => new SqliteException("synthetic", 5)
        };
        var failures = 0; var successful = 0;
        IdleTickGuard.Run(() => throw error, () => failures++);
        IdleTickGuard.Run(() => successful++, () => failures++);
        Assert.Equal(1, failures); Assert.Equal(1, successful);
    }

    [Fact]
    public void Unexpected_programming_error_is_not_silently_swallowed() =>
        Assert.Throws<InvalidOperationException>(() => IdleTickGuard.Run(() => throw new InvalidOperationException(), () => { }));
}
