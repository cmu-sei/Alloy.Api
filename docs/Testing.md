Alloy.Api has an automated test suite in the `Alloy.Api.Tests` project. This document says how to run it, how the harness is built, and what is particular to Alloy. The parts every Crucible API shares are described once, in the Crucible API test standard (`agent-docs/api-testing/` of the workspace: `README.md` for the harness, `CONVENTIONS.md` for how tests are written); this document points there rather than repeating them.

# Testing

The suite is built on xUnit v3 and NSubstitute and runs against a real PostgreSQL instance started in a container, with Alloy's real migrations. These are not isolated unit tests. A typical test sends an HTTP request to the application hosted in process, through the real `Startup`, the real MVC filters, the real claims transformer, the real authorization service and handlers, the real mappings and a real database, then asserts on the response, on what changed in the database, and on what was broadcast through `EngineHub`. Only the collaborators that leave the process are replaced: the identity provider, Player, Caster and Steamfitter.

# Running the tests

```bash
dotnet test Alloy.Api.Tests
dotnet run --project Alloy.Api.Tests -- --xunit-diagnostics on    # prints the database provider banner
dotnet test Alloy.Api.Tests --filter-class "*.EventControllerTests"
```

The suite runs on Microsoft.Testing.Platform (`"test": { "runner": "Microsoft.Testing.Platform" }` in `global.json`), which xunit.v3 4 requires on the .NET 10 SDK, so test options are xUnit's own (`--filter-class`, `--filter-method`, `--xunit-diagnostics`; see `dotnet test Alloy.Api.Tests --help`) rather than VSTest's `--filter` and `-- xUnit.…` settings. The banner is printed with `dotnet run` because `dotnet test` does not forward the test app's diagnostic messages.

Docker must be running. The suite starts and disposes its own PostgreSQL container (`postgres:16-alpine`) through Testcontainers when the first test asks for a database, so nothing is installed and no development database is touched; tests that take no database (the Caster run helpers, the Caster workspace name, the queue, the mapping and handler tests) run without Docker.

# Coverage

```bash
dotnet test Alloy.Api.Tests --results-directory TestResults/coverage \
  --coverlet --coverlet-output-format cobertura \
  --coverlet-include "[Alloy.Api]*" --coverlet-include "[Alloy.Api.Data]*" \
  --coverlet-exclude "[*.Migrations.PostgreSQL]*" --coverlet-exclude "[*.Tests]*" \
  --coverlet-exclude-by-file "**/.nuget/packages/**/*.cs" --coverlet-exclude-by-file "**/Migrations/**/*.cs" \
  --coverlet-exclude-by-attribute GeneratedCodeAttribute --coverlet-exclude-by-attribute CompilerGeneratedAttribute \
  --coverlet-exclude-by-attribute ExcludeFromCodeCoverageAttribute --coverlet-exclude-by-attribute Obsolete \
  --coverlet-skip-auto-props
```

Coverage comes from `coverlet.MTP`, the Microsoft.Testing.Platform form of coverlet, and is opt-in through `--coverlet`. The include filters keep the figure to `Alloy.Api` and `Alloy.Api.Data` (without them coverlet also instruments third-party assemblies that ship sources), and the rest exclude `Alloy.Api.Migrations.PostgreSQL`, the test assembly, the `Crucible.Common.EntityEvents` content files and generated code. On the same code this reports the same figure as the VSTest run did (4,565 of 5,643 lines). Read cobertura totals from the root element's `lines-covered` and `lines-valid`. Coverage is a local diagnostic; CI neither collects nor gates on it.

# Build settings

- `Alloy.Api.Tests/Directory.Build.props` (the standard's) turns on `TreatWarningsAsErrors` for the test project only, so the xUnit analyzers fail the build (xUnit1051 makes every awaited call take `Ct`), and keeps the NuGet audit codes as warnings. The repository has no root `Directory.Build.props`, so the application projects keep their own settings.
- The root `.editorconfig` raises xUnit1004, so `[Fact(Skip = ...)]` fails the build.
- There is no central package management in this repository, so the test packages carry their versions as `Version=` attributes in `Alloy.Api.Tests.csproj`. `Microsoft.AspNetCore.Mvc.Testing`, `Microsoft.AspNetCore.SignalR.Client` (for `EngineHub`'s real-connection test) and `Testcontainers.PostgreSql` are not referenced here: they come through `Crucible.Common.Testing`, at the versions its release was built and tested with, which can be a later 10.0 patch than `Alloy.Api`'s own ASP.NET Core packages. Its EF Core and Npgsql dependencies are floors, so the test project resolves the versions `Alloy.Api` references.
- `ImplicitUsings` stays off, as in the API projects; each file names its usings. Nullable is off.
- A build of the test project rebuilds `Alloy.Api`, which reports CS1573 for documented actions whose `CancellationToken` has no `<param>` tag. The test project's own build is warning-free apart from the NuGet audit.
- The suite runs on Microsoft.Testing.Platform: `global.json` selects it for `dotnet test`, and `UseMicrosoftTestingPlatformRunner` in the project file builds the test app for it. Coverage comes from `coverlet.MTP`; `xunit.runner.visualstudio` and `Microsoft.NET.Test.Sdk` are not referenced (both VSTest only).
- CI is the shared `dotnet-test.yaml` workflow in cmu-sei/Crucible-Github-Actions, called from `.github/workflows/build-and-test.yml`; it reads the runner from `global.json`.

# How the harness works

The harness is the standard's. Its app-neutral half is the `Crucible.Common.Testing` package from cmu-sei/crucible-common-dotnet (namespace `Crucible.Common.Testing`, imported by the project file), shared by the Crucible APIs that have moved to it: `CrucibleApiFactory`, the base classes, `PostgresTestDatabase`, `TestSessions` and `AddTestDatabase`, `TestAuthHandler` and `AddTestAuthentication`, `HubRecorder`, `HubHarness` and `StubHttpMessageHandler`. Its README describes them, and the standard's README the recorder rule and the isolation model. What is Alloy's own, in `Alloy.Api.Tests/Support/`:

## Fixtures and the host

- `DatabaseFixture` wraps `PostgresTestDatabase<AlloyContext>` with the database name `alloy`, the migrations assembly `Alloy.Api.Migrations.PostgreSQL` and `AlloyContextFactory`. Each test's database is a clone of a template migrated once.
- `AlloyAppFactory` is the run-wide factory (an assembly fixture, one host for the run). `Program.Main` runs `InitializeDatabase` with no switch that skips it, so the factory takes the template's **step 1B**: the host gets a throwaway clone of its own (`DatabaseFixture.HostSession()`, the package's `PostgresTestDatabase.HostSession`), passed as the `Database:Provider` and `ConnectionStrings:PostgreSQL` host settings, where migrating is a no-op. `AddTestDatabase<AlloyContext>` routes a request to the database of the test that sent it, by its `X-Test-Session` header; its argument, `() => HasStarted ? null : DatabaseFixture.HostSession()`, lets `InitializeDatabase` (which resolves the context outside any request) reach the host's database, over that session's own services so the seed's entity events reach no real handler or recorder, until the host has started, and throws afterwards. The factory derives from `CrucibleApiFactory<Program>`, whose `CreateHost` builds the one host under a lock, because `WebApplicationFactory.StartServer` takes none and two tests asking for their first client at once would otherwise each run `Program.Main`.
- The host runs in Production, so `JsonExceptionFilter` answers as deployed: a handled exception's message in `Title`, a 500's in `Detail` under the title "A server error occurred.", never the stack trace.
- `TestConfiguration` turns off the claims cache (one host serves the run, and the cache is keyed on user id), and gives `ResourceOwnerAuthorization` a user name and password, which IdentityModel requires before Alloy can ask for its own token. Roles and groups from the token stay on as shipped: `TestAuthHandler` mints no `realm_access` or `groups` claim, so permissions come only from seeded rows; `UserClaimsServiceTests` covers the token path.

## What is replaced

- **Token validation**: the package's `TestAuthHandler`, which `AddTestAuthentication` registers under its own scheme name (the default) and under `Bearer`, which `EngineHub`'s `[Authorize(AuthenticationSchemes = "Bearer")]` names; it replaces the handler of Startup's JWT bearer scheme rather than adding a second one. The handler reads `X-Test-User` and `X-Test-Name`, and `X-Test-Scope` in `DefaultPolicyScopeTests`; its claim headers stay off (`ClaimHeaders`), since no test sends one. Actor clients also carry an `Authorization: Bearer token-of-<actor id>` header, which the handler ignores: production requests always carry one, `Add{Player,Caster,Steamfitter}ApiClient` forward it to the sibling APIs (the Caster and Steamfitter clients cannot be built without it), and a test can assert the caller's token reached the sibling (`BearerToken(actor)`).
- **`IHubContext<EngineHub>`**: the package's `HubRecorder<EngineHub>` (`Factory.Hub<EngineHub>()`, registered with `AddHubRecorder`). Alloy's handlers broadcast with `Clients.Groups(id, admin group)`, which the recorder files under each group: read it with `Factory.Hub<EngineHub>().ToGroup(id)` for an id the test seeded, and `ToGroups(id, admin group)` for the call itself.
- **`IHttpClientFactory`**: the package's `StubHttpClientFactory` over `Factory.OutboundHttp`, which the `CrucibleApiFactory` base registers. `TestIdentity` fixes the identity provider's discovery, keys and token answers on it at construction, (the shipped `http://localhost:5000` authority); `OutboundHttp.RespondJson(url, body)` arranges a JSON answer. Player, Caster and Steamfitter answer at the shipped `ClientSettings:urls` (`http://localhost:4300/`, `:4309/`, `:4400/`); arrange a url keyed on an id the test minted (`http://localhost:4300/api/views/{viewId}`), and every other url answers 404.
- **The hosted services** (`AlloyBackgroundService`, `AlloyQueryService`) are removed, by the base. The singleton `IAlloyEventQueue` stays real; nothing takes from it in the host.
- **Logs**: the host's log lines go to the output of the test whose request wrote them (the base's per-test log routing); a line no test owns, such as host startup, goes to the run's diagnostic messages, which `dotnet run --project Alloy.Api.Tests -- --xunit-diagnostics on` prints (`dotnet test` drops them; CI runs the former).

## Actors

`TestActor` mirrors `UserClaimsService.GetPermissionClaims`. `Root` holds the seeded Administrator role. `Actor()` seeds:

- `WithSystemPermissions(...)` (a role minted for the actor) or `WithRole(id)` (a seeded role such as `TestData.Roles.ContentDeveloper`).
- `OnEvent(eventId, permissions | roleId, throughGroup)` and `OnEventTemplate(...)`: a membership that always names its role, because the membership tables default `role_id` to the seeded Member role (view and edit). `throughGroup: true` puts the membership on a group the actor joins, the transformer's group path.
- `InGroup(groupId, role)`: a group membership; a `Manager` holds `ManageMembership` on the group. `InGroup(groupId, GroupPermission.ManageMembership)` seeds that same row for a test that names the permission a group gate reads; no role grants `EditGroup`, so asking for it throws.
- `OnNewEvent(templateId, permissions)`, `OnNewEventTemplate(permissions)`, `OnNewGroup(role)` (or `OnNewGroup(GroupPermission.ManageMembership)`): mint the resource too, for a denied test's near miss (the right permission on another event, template or group). A minted template is unpublished, because a published template grants `ViewEventTemplate` to every user. The minted ids are on `NewEvents`, `NewEventTemplates`, `NewGroups`.

A denied test names what the caller holds: `Update_is_forbidden_for_a_member_holding_only_ViewEvent`, `Get_is_forbidden_for_a_caller_holding_ViewEvent_only_on_another_event`.

## Scopes, the hub's connection and metrics

`Startup` requires every scope of `Authorization:AuthorizationScope` twice in front of a controller (the MVC-wide `AuthorizeFilter` with `RequireScope`, and the default policy behind `BaseController`'s `[Authorize]`), and the default policy alone behind `EngineHub`'s `[Authorize]` and the Prometheus endpoint (`/metrics`, `RequireAuthorization()`). `Infrastructure/Extensions/DefaultPolicyScopeTests` sends each family a token missing one scope at a time through the shared handler's `X-Test-Scope` opt-in, with a caller holding the route's permission. `Hubs/EngineHubConnectionTests` connects an actor to `/hubs/engine` over WebSockets (the package's `HubConnectionFor`: `SkipNegotiation`, a `TestServer` WebSocket client carrying the actor's and the session's headers, disposed at teardown), so a hub method reads the test's database; a negotiate request without an identity is a 401.

## Reading responses

- `ReadAsync<T>` in Alloy's `ApiTestBase` hides the shared one: Alloy writes a null `Guid?` as `""` (`JsonNullableGuidConverter`), which the shared `TestJson.Options` cannot read, so it calls the shared `ReadAsync<T>(response, AlloyJson)` (the shared options plus Alloy's converters). Send request bodies with `AlloyJson` too.
- The shared `AssertJsonError(status, response)` asserts the body `JsonExceptionFilter` answers an exception with: a `ProblemDetails` sent as `application/json`, and returns it; a characterized 500 asserts its `Detail`. The shared `AssertProblem` (`application/problem+json`) fits only the `[ApiController]` answer to a body or route value that does not bind.

## Service tests

`ServiceTestBase` and `ApiTestHost` construct services with options a test chose, without the web host: the launch and end worker (`AlloyBackgroundService.ProcessEventAsync`, which reads `ClientOptions` through `IOptionsMonitor` and resolves a context and the resource-owner options per scope), `EventService` where a request's own stale context is the subject, and `EventTemplateService` where a request cancelled during a reference check is. The host registers the context per scope over the test's database, the real authorization service and handlers, the Startup client registrations, and a `FakeSiblingApis` per host. `ApiTestHostOptions` defaults to two retries, one-minute Caster waits and a zero poll interval. `ApiTestHostTests` constructs what the host offers.

`FakeSiblingApis` is an app extra: Player, Caster and Steamfitter answered by a script (`Handle`), and the identity provider answered by itself. The worker's subject is a conversation (a run that reads `Planning` and then `Applying`, a save-state conflict followed by a terminal status, an end request arriving while a poll is in flight), and its scripts pick the status per request, throw after changing state (a response lost after the call took effect), read the request body and await an end request mid-call. The shared stub's route rules answer with a fixed status, and `AnswersJson(route, Func<string>)` computes only a 200 body synchronously, so they cannot express those. It is owned by one test, never registered in the run-wide host; `ApiTestHost` registers the package's `StubHttpClientFactory` over it, and `CasterApiExtensionsTests` builds its client the same way.

## Self-tests

`DatabaseHarnessTests` (isolation probed on `system_roles.name`, the uniquely indexed column), `HttpHarnessTests` (on `api/system-roles`), `TestActorTests` (each actor shape through the real `UserClaimsService`) and `ApiTestHostTests`. When the harness breaks, these fail first.

# Adding a test

Follow `agent-docs/api-testing/CONVENTIONS.md`: sentences for names, `Ct` everywhere, re-read through `NewContext()`, mothers from `TestData`, callers from `Actor()`, near misses for every denied case, recorders keyed on ids the test owns. Derive from `ApiTestBase` to send a request, `ServiceTestBase` to construct the worker or a service with options, `DatabaseTestBase` for the database alone, or nothing.

Authorization is covered per call site (CONVENTIONS.md section 4). For every authorization call site, each permission value it reads has an allowed test whose caller holds exactly that value, never `Root`. Each tier of a multi-tier gate (the system tier, and the resource tier: an event, an event template or a group) has a near miss of its own: a caller holding a neighbouring permission of that tier, or the same value on another resource, refused by that site. For example, `EventTemplateController.Update` asks for `SystemPermission.EditEventTemplates` or `EventTemplatePermission.EditEventTemplate` on the route's template, so it has an allowed test for each (`Update_by_a_caller_holding_EditEventTemplates_stores_the_change`, `Update_by_a_member_holding_EditEventTemplate_stores_the_change`) and a near miss for each tier (`Update_is_forbidden_for_a_caller_holding_only_CreateEventTemplates`, `Update_is_forbidden_for_a_member_holding_only_ViewEventTemplate`, `Update_is_forbidden_for_a_caller_holding_EditEventTemplate_only_on_another_template`).

A defect the tests find is characterized by a passing test of the current behaviour and described in `agent-docs/api-test-bugs/alloy.api.md` of the workspace, never in a test comment (CONVENTIONS.md section 3).

`FakeSiblingApis` rejects an HTTP request whose supplied cancellation token is already cancelled before dispatching it to the script. Its `LastRequestToken` exposes the token of the last sibling request for forwarding assertions. The handler belongs to one test's service host, and the application services and generated HTTP clients remain real.

# Layout

```
Alloy.Api.Tests/
  AssemblyFixtures.cs   the assembly fixtures: DatabaseFixture and AlloyAppFactory
  CasterWorkspaceNameTests.cs
                        the Caster workspace name built from a user's display name
  Controllers/          every controller over HTTP: gates, persistence, broadcasts
  Services/             the worker, EventService, EventTemplateService, EventLifecycle, the queue,
                        UserClaimsService
  Hubs/                 EngineHub through the package's HubHarness, and its [Authorize] over a real WebSocket connection
  Infrastructure/       authorization handlers and service, the scope policy, the exception filter,
                        the Caster run helpers, mapping
  Data/                 the migrations (EndRequestedAt and RemoveCreateEventsGrant, up and down) and
                        the model snapshot
  Support/              the harness: Alloy's files, the self-tests, the extras (FakeSiblingApis,
                        TestIdentity); the rest is the Crucible.Common.Testing package
```

# Continuous integration

`.github/workflows/build-and-test.yml` is the standard's workflow with this repository's test project filled in; `sync.sh` keeps it identical. It runs on pull requests and pushes to `main`, builds, runs the suite with the provider banner on, greps `[Alloy.Api.Tests] database provider: PostgreSQL` from the log, and uploads the TRX as `test-results`. Testcontainers starts its own PostgreSQL, so the job has no `services:` block.
