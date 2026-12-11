// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

// The run-wide factory, database gate step 1B (Program.Main runs InitializeDatabase with no switch), with
// the shared HubRecorder for the one hub and the shared StubHttpMessageHandler for every outbound call.

using Alloy.Api.Data;
using Alloy.Api.Hubs;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Sdk;

namespace Alloy.Api.Tests.Support;

/// <summary>
/// Hosts <c>Alloy.Api</c> in process over <c>TestServer</c>, so that tests drive the real application: the
/// real <c>Startup</c>, the real MVC filters, the real authorization stack and the real claims
/// transformer.
/// </summary>
/// <remarks>
/// <para>
/// One instance serves the whole run, declared in <c>AssemblyFixtures.cs</c>. Everything the application
/// registers as a singleton is therefore shared by every test, which is what
/// <see cref="TestConfiguration"/>'s claims-caching entry and the per-test database routing
/// (<c>AddTestDatabase</c>) exist to deal with. Only three things are not the application's own: token
/// validation (<see cref="TestAuthHandler"/>), the context registration (<c>AddTestDatabase</c>), and the
/// collaborators that leave the process. The base factory removes the hosted services, answers every
/// outbound request from <c>OutboundHttp</c>, builds the host once, and routes the host's log lines to the
/// output of the test whose request wrote them.
/// </para>
/// <para>
/// No Crucible API's Program matches the CreateHostBuilder convention HostFactoryResolver looks for, so
/// WebApplicationFactory runs <c>Program.Main</c>, and Main runs <c>InitializeDatabase</c>. Alloy has no
/// switch that skips it, so the host gets a throwaway clone of the migrated template
/// (<see cref="DatabaseFixture.HostSession"/>); migrating it is a no-op and the empty <c>SeedData</c>
/// adds nothing.
/// </para>
/// <para>
/// The singleton <c>IAlloyEventQueue</c> stays real. With the hosted services removed nothing takes from
/// it, so a launch, end or redeploy request only adds to it; the worker is tested by
/// <c>AlloyBackgroundServiceTests</c>, which drives one of its own.
/// </para>
/// </remarks>
public sealed class AlloyAppFactory : CrucibleApiFactory<Program>
{
    /// <summary>
    /// Answers the identity provider on <c>OutboundHttp</c>. Player, Caster and Steamfitter are at the
    /// shipped <c>ClientSettings:urls</c>; a test arranges a url of its own there, keyed on an id it minted.
    /// </summary>
    public AlloyAppFactory(IMessageSink diagnostics) : base(diagnostics) => TestIdentity.Arrange(OutboundHttp);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);

        // Production, so the developer exception page stays off and JsonExceptionFilter answers as it
        // does in a deployment (a 500's message in Detail, never the stack trace).
        builder.UseEnvironment("Production");

        // 1B. Main's InitializeDatabase needs a real database to migrate and seed.
        builder.UseSetting("Database:Provider", "PostgreSQL");
        builder.UseSetting("ConnectionStrings:PostgreSQL", DatabaseFixture.HostSession().ConnectionString);

        builder.ConfigureAppConfiguration(configuration =>
            configuration.AddInMemoryCollection(TestConfiguration.Values));

        builder.ConfigureTestServices(services =>
        {
            // EngineHub names the Bearer scheme ([Authorize(AuthenticationSchemes = "Bearer")]), so
            // Startup's Bearer scheme gets the test handler as well as the test scheme of its own, which is
            // the default.
            services.AddTestAuthentication(options => options.Schemes.Add(JwtBearerDefaults.AuthenticationScheme));

            // InitializeDatabase resolves the context from a scope of its own, outside any request, where
            // there is no X-Test-Session header to route by. Until the host has started, such a resolution
            // gets the host's own database, over that session's own services, so the seed's entity events
            // never reach the real handlers or the hub recorder; afterwards it throws, so a stray
            // resolution outside a request still fails loudly.
            services.AddTestDatabase<AlloyContext>(() => HasStarted ? null : DatabaseFixture.HostSession());

            services.AddHubRecorder(Hub<EngineHub>());
        });
    }
}
