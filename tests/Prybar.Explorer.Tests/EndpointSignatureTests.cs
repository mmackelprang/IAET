using System.Net;
using System.Text.Json;
using FluentAssertions;
using Prybar.Core.Abstractions;
using Prybar.Core.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Prybar.Explorer.Tests;

/// <summary>Runs on the real web server, because it decodes a path differently from the test server.</summary>
public sealed class EndpointSignatureTests : IAsyncLifetime
{
    private static readonly Guid Session = Guid.Parse("11111111-0000-0000-0000-000000000002");
    private static readonly string[] Paths = ["/a%20b/c", "/files/x%2Fy", "/plain/z", "/100%25"];

    private readonly string _root = Directory.CreateTempSubdirectory("prybar-signature").FullName;
    private Uri? _address;
    private WebApplication? _app;

    public async Task InitializeAsync()
    {
        var catalog = Substitute.For<IEndpointCatalog>();
        catalog.ListSessionsAsync(Arg.Any<CancellationToken>()).Returns(
            [new CaptureSessionInfo { Id = Session, Name = "s", TargetApplication = "t", Profile = "p", StartedAt = DateTimeOffset.UnixEpoch }]);
        catalog.GetRequestsBySessionAsync(Session, Arg.Any<CancellationToken>()).Returns(Paths.Select(p => new CapturedRequest
        {
            Id = Guid.NewGuid(),
            SessionId = Session,
            Timestamp = DateTimeOffset.UnixEpoch,
            HttpMethod = "GET",
            Url = "https://x.test" + p,
            RequestHeaders = new Dictionary<string, string>(),
            ResponseStatus = 200,
            ResponseHeaders = new Dictionary<string, string>(),
            DurationMs = 1,
        }).ToList());
        catalog.GetResponseBodiesAsync(Session, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Paths.Any(p => call.ArgAt<string>(1) == "GET " + p) ? ["{}"] : new List<string>());

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(catalog);
        _app = ExplorerApp.Build(builder, null, _root);
        await _app.StartAsync();
        _address = new Uri(_app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
            await _app.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    public static TheoryData<string> Signatures => new(Paths.Select(p => "GET " + p));

    [Theory]
    [MemberData(nameof(Signatures))]
    public async Task Signature_is_decoded_once(string signature)
    {
        using var client = new HttpClient { BaseAddress = _address };
        var encoded = Uri.EscapeDataString(signature);

        var page = await client.GetStringAsync(new Uri($"/endpoint/{Session}/{encoded}", UriKind.Relative));
        page.Should().Contain("1 request(s) captured");

        var requests = await client.GetStringAsync(new Uri($"/api/sessions/{Session}/endpoints/{encoded}/requests", UriKind.Relative));
        JsonDocument.Parse(requests).RootElement.GetArrayLength().Should().Be(1);

        var schema = await client.GetAsync(new Uri($"/api/sessions/{Session}/endpoints/{encoded}/schema", UriKind.Relative));
        schema.StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
