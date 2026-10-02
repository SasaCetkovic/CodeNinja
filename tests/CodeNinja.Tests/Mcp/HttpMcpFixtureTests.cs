using System.Net;
using System.Net.Sockets;
using CodeNinja.Config;
using CodeNinja.Mcp;

namespace CodeNinja.Tests.Mcp;

public sealed class HttpMcpFixtureTests
{
    [Fact]
    public async Task BindCollisionRetriesOnAFreshPortAndServesMcp()
    {
        var held = new TcpListener(IPAddress.Loopback, 0);
        held.Start();
        try
        {
            int heldPort = ((IPEndPoint)held.LocalEndpoint).Port, freePort = 0, calls = 0;
            int NextPort() => ++calls == 1 ? heldPort : freePort = HttpMcpFixture.ProbeFreePort();
            await using var fixture = new HttpMcpFixture(NextPort);
            Assert.True(calls >= 2, $"calls {calls}");
            Assert.Equal(freePort, fixture.Url.Port);
            Assert.NotEqual(heldPort, fixture.Url.Port);
            await using var catalog = await McpConnections.ConnectAsync(".", new McpSettings(
                new Dictionary<string, McpServerSettings> { ["retry"] = new(Type: "http", Url: fixture.Url.ToString()) }));
            Assert.Equal("remote", Assert.Single(catalog.Tools).RawName);
        }
        finally { held.Stop(); }
    }

    [Fact]
    public void ExhaustedBindAttemptsRethrowHttpListenerException()
    {
        var held = new TcpListener(IPAddress.Loopback, 0);
        held.Start();
        try
        {
            int heldPort = ((IPEndPoint)held.LocalEndpoint).Port, calls = 0;
            Assert.Throws<HttpListenerException>(() => new HttpMcpFixture(() => { calls++; return heldPort; }));
            Assert.Equal(HttpMcpFixture.BindAttempts, calls);
        }
        finally { held.Stop(); }
    }
}
